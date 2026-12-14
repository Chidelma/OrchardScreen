using OrchardScreen.Client;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class ViewportTests
{
    [Fact]
    public void PresentedCanvasMapsTheVisiblePointUntilItsDisplayMoves()
    {
        var layout = new DisplayLayout(3626, 1200, 7252, 2400, uint.MaxValue, 0,
            [new(81, new(0, 0, 1706, 1066), new(0, 0, 3412, 2132), 1),
             new(89, new(1706, 0, 1920, 1200), new(3412, 0, 3840, 2400), 0)]);
        var region = layout.PresentedRegion((3412, 2132));
        var view = Viewport.Create(new(3412, 2132, 1, 1), region, ScaleMode.Actual, 0, 0, region.PixelSize);
        Assert.True(view.Map(1191, 2038, false, out int x, out int y));
        Assert.Equal((595, 1019), (x, y));
        Assert.Equal((1190, 2038), region.PointerPixels(x, y));
        // A resent layout with the same geometry, or a video recovery, keeps the mapping usable.
        Assert.True(layout with { Displays = [.. layout.Displays] } is var resent && resent.StillMaps(view.Region));
        // The display grew or moved: the old picture no longer says where a click lands.
        Assert.False((layout with { Displays = [layout.Displays[0] with { ScaledBounds = new(0, 0, 3840, 2160) }, layout.Displays[1]] })
            .StillMaps(view.Region));
        Assert.False((layout with { Displays = [layout.Displays[0] with { ScaledBounds = new(3840, 0, 3412, 2132) },
            layout.Displays[1] with { ScaledBounds = new(0, 0, 3840, 2400) }] }).StillMaps(view.Region));
        Assert.False((layout with { Displays = [] }).StillMaps(view.Region));
        Assert.True(layout.StillMaps(layout.FramebufferRegion));
        Assert.False(layout.StillMaps(default));
    }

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

    [Fact]
    public void ActualCentersTheDecodedCanvasAndMapsItsBoundsToTheRfbDesktop()
    {
        var size = SurfaceSize.FromDips(1100, 1000, 2, 1.25f);
        var view = Viewport.Create(size, 3840, 2160, ScaleMode.Actual, 0, 0, sourceSize: (1920, 1080));

        Assert.Equal((1920d, 1080d, 140d, 85d), (view.DrawWidth, view.DrawHeight, view.Left, view.Top));
        Assert.False(view.Map(69.99, 68, false, out _, out _));
        Assert.True(view.Map(70, 68, false, out int x, out int y));
        Assert.Equal((0, 0), (x, y));
        Assert.True(view.Map(550, 500, false, out x, out y));
        Assert.Equal((1920, 1080), (x, y));
        Assert.True(view.Map(1029.9, 931.9, false, out x, out y));
        Assert.Equal((3839, 2159), (x, y));
        Assert.False(view.Map(1030, 932, false, out _, out _));
    }

    [Fact]
    public void ActualLimitsPanToSourcePixelsAndClampsCapturedInputToRfbPixels()
    {
        var view = Viewport.Create(new(800, 600, 1, 1), 3840, 2160, ScaleMode.Actual, 2000, 100,
            sourceSize: (1920, 1080));

        Assert.Equal((-1120d, -100d), (view.Left, view.Top));
        Assert.True(view.Map(0, 0, false, out int x, out int y));
        Assert.Equal((2240, 200), (x, y));
        Assert.True(view.Map(-2000, 2000, true, out x, out y));
        Assert.Equal((0, 2159), (x, y));
    }

    [Theory]
    [InlineData(3840, 2160, 1566, 694)]
    [InlineData(1920, 1080, 783, 347)]
    public void ActualMapsTheSame4kSourcePixelIntoTheNegotiatedInputSpace(
        int inputWidth, int inputHeight, int expectedX, int expectedY)
    {
        var size = SurfaceSize.FromDips(1280, 1440, 1.5f, 1.25f);
        var view = Viewport.Create(size, inputWidth, inputHeight, ScaleMode.Actual, 66, 194,
            sourceSize: (3840, 2160));

        // (1000, 400) DIPs place the pointer at (1500, 500) surface pixels.
        // The scroll offsets bring source pixel (1566, 694) under that point.
        Assert.True(view.Map(1000, 400, false, out int x, out int y));
        Assert.Equal((expectedX, expectedY), (x, y));
    }

    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(1920, 1080)]
    public void ActualMapsTheLastVisible4kPixelToTheLastInputCoordinate(int inputWidth, int inputHeight)
    {
        var view = Viewport.Create(new(1920, 1080, 1, 1), inputWidth, inputHeight, ScaleMode.Actual, 1920, 1080,
            sourceSize: (3840, 2160));
        Assert.Equal((3840d, 2160d, -1920d, -1080d), (view.DrawWidth, view.DrawHeight, view.Left, view.Top));
        Assert.True(view.Map(0, 0, false, out int x, out int y));
        Assert.Equal((inputWidth / 2, inputHeight / 2), (x, y));
        Assert.True(view.Map(1919, 1079, false, out x, out y));
        Assert.Equal((inputWidth - 1, inputHeight - 1), (x, y));
    }

    [Theory]
    [InlineData(3840, 2160, 1566, 694)]
    [InlineData(1920, 1080, 783, 347)]
    public void FitMapsTheSamePointAfter4kVideoFallsBackToA1080pFramebuffer(
        int inputWidth, int inputHeight, int expectedX, int expectedY)
    {
        var surface = new SurfaceSize(1920, 1200, 1, 1);
        var video = Viewport.Create(surface, inputWidth, inputHeight, ScaleMode.Fit, 0, 0, sourceSize: (3840, 2160));
        var framebuffer = Viewport.Create(surface, inputWidth, inputHeight, ScaleMode.Fit, 0, 0, sourceSize: (1920, 1080));

        Assert.Equal((0.5, 1d), (video.Scale, framebuffer.Scale));
        Assert.True(video.Map(783, 407, false, out int videoX, out int videoY));
        Assert.True(framebuffer.Map(783, 407, false, out int framebufferX, out int framebufferY));
        Assert.Equal((expectedX, expectedY), (videoX, videoY));
        Assert.Equal((videoX, videoY), (framebufferX, framebufferY));
    }

    [Fact]
    public void FitUsesTheDisplayedAspectRatioAndMapsEachRfbAxisIndependently()
    {
        var view = Viewport.Create(new(800, 600, 1, 1), 1024, 768, ScaleMode.Fit, 0, 0,
            sourceSize: (1920, 1080));

        Assert.Equal((800d, 450d, 0d, 75d), (view.DrawWidth, view.DrawHeight, view.Left, view.Top));
        Assert.False(view.Map(400, 74, false, out _, out _));
        Assert.True(view.Map(600, 300, false, out int x, out int y));
        Assert.Equal((768, 384), (x, y));
    }
}
