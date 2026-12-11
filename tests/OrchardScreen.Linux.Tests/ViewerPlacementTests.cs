using Avalonia;
using OrchardScreen.Linux;
using OrchardScreen.Viewer.Rendering;

namespace OrchardScreen.Linux.Tests;

public class ViewerPlacementTests
{
    [Fact]
    public void AtOneToOneTheMacGetsTheWindowsPixels() =>
        Assert.Equal(new DesktopSize(1728, 1000, 1728, 1000), new ViewerPlacement(default, new Size(1728, 1000), 1).Desktop);

    [Fact]
    public void AtTwiceTheScaleTheMacGetsARetinaDisplay() =>
        Assert.Equal(new DesktopSize(3456, 2000, 1728, 1000), new ViewerPlacement(default, new Size(1728, 1000), 2).Desktop);

    [Fact]
    public void AVeryLargeWindowIsCappedAt4K() =>
        Assert.Equal(new DesktopSize(3840, 2160, 3840, 2160), new ViewerPlacement(default, new Size(5000, 2812), 1).Desktop);

    [Fact]
    public void ATinyWindowAsksForNothing() =>
        Assert.Null(new ViewerPlacement(default, new Size(300, 150), 1).Desktop);
}
