using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Rendering;

internal readonly record struct DesktopSize(int RenderWidth, int RenderHeight, int LogicalWidth, int LogicalHeight)
{
    internal static DesktopSize From(PresentationRegion region) =>
        new(region.Pixels.Width, region.Pixels.Height, region.LogicalWidth, region.LogicalHeight);

    internal static DesktopSize? Match(double dipWidth, double dipHeight, double scaleX, double scaleY,
        int maxWidth = 3840, int maxHeight = 2160)
    {
        if (dipWidth < 320 || dipHeight < 200 || scaleX <= 0 || scaleY <= 0 ||
            !double.IsFinite(dipWidth) || !double.IsFinite(dipHeight) ||
            !double.IsFinite(scaleX) || !double.IsFinite(scaleY)) return null;

        int backingScale = Math.Min(scaleX, scaleY) >= 1.5 ? 2 : 1;
        double width = backingScale == 2 ? dipWidth : dipWidth * scaleX;
        double height = backingScale == 2 ? dipHeight : dipHeight * scaleY;
        double factor = Math.Min(1, Math.Min(maxWidth / (backingScale * width), maxHeight / (backingScale * height)));
        // Recover the nearest pixel from WinUI's fractional DIP measurement before aligning it.
        static int Even(double pixels, int limit) => Math.Min((int)Math.Round(pixels), limit) & ~1;
        int logicalWidth = Even(width * factor, maxWidth / backingScale);
        int logicalHeight = Even(height * factor, maxHeight / backingScale);
        if (logicalWidth < 2 || logicalHeight < 2) return null;
        return new(logicalWidth * backingScale, logicalHeight * backingScale, logicalWidth, logicalHeight);
    }
}

// Owned by the UI thread. A 0x451 may select a different size from the request.
internal sealed class WindowResolution(DesktopSize initial)
{
    private DesktopSize lastRequested = initial;
    private bool awaitingLayout;
    internal DesktopSize Current { get; private set; } = initial;
    internal DesktopSize? Desired { get; set; }

    internal void Confirm(DesktopSize accepted)
    {
        Current = accepted;
        awaitingLayout = false;
    }

    internal void ResetRequest()
    {
        if (!awaitingLayout) lastRequested = Current;
    }

    internal DesktopSize? TakeRequest(bool mediaBusy)
    {
        if (awaitingLayout || mediaBusy || Desired is not { } size || size == lastRequested || size == Current)
            return null;
        awaitingLayout = true;
        return lastRequested = size;
    }
}
