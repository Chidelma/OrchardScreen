using RfbDesk.Viewer.Rendering;

namespace RfbDesk.Viewer.Tests;

public class ViewportTests
{
    [Fact]
    public void FitAndInputSharePhysicalLetterboxWithNonSquareDpi()
    {
        var size = SurfaceSize.FromDips(100, 80, 2, 1.25f);
        var view = Viewport.Create(size, 80, 80, ScaleMode.Fit, 0, 0);
        Assert.Equal((200, 100, 50d, 0d, 1.25), (size.Width, size.Height, view.Left, view.Top, view.Scale));
        Assert.False(view.Map(24.99, 20, false, out _, out _));
        Assert.True(view.Map(25, 0, false, out int x, out int y));
        Assert.Equal((0, 0), (x, y));
        Assert.True(view.Map(74.99, 79.99, false, out x, out y));
        Assert.Equal((79, 79), (x, y));
        Assert.False(view.Map(75, 20, false, out _, out _));
        Assert.True(view.Map(-10, 100, true, out x, out y));
        Assert.Equal((0, 79), (x, y));
    }

    [Fact]
    public void ActualPansInPixelsAndCentersSmallerDimensionOnPixelBoundary()
    {
        var size = SurfaceSize.FromDips(40, 60, 1.5f, 1.5f);
        var view = Viewport.Create(size, 160, 55, ScaleMode.Actual, 1000, 40);
        Assert.Equal((-100d, 17d, 1d), (view.Left, view.Top, view.Scale));
        Assert.False(view.Map(5, 10, false, out _, out _));
        Assert.True(view.Map(2, 12, false, out int x, out int y));
        Assert.Equal((103, 1), (x, y));
        Assert.False(view.Map(41, 20, false, out _, out _));
    }
}
