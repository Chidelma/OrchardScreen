using OrchardScreen.Client;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class DirtyRegionTests
{
    [Fact]
    public void DirtyRegionCoalescesContainedAndAdjacentStripsWhileKeepingDistantRectsSeparate()
    {
        // Stacked horizontal strips collapse into one upload with zero wasted pixels.
        var strips = new List<Rectangle> { new(0, 0, 1920, 64), new(0, 64, 1920, 64), new(0, 128, 1920, 64) };
        DirtyRegion.Coalesce(strips);
        Assert.Equal([new Rectangle(0, 0, 1920, 192)], strips);

        // Duplicate and contained rectangles collapse cleanly.
        var overlap = new List<Rectangle> { new(10, 10, 100, 100), new(20, 20, 30, 30), new(10, 10, 100, 100), new(0, 0, 0, 5) };
        DirtyRegion.Coalesce(overlap);
        Assert.Equal([new Rectangle(10, 10, 100, 100)], overlap);

        // Tiny rects at opposite corners stay separate instead of uploading the whole screen.
        var distant = new List<Rectangle> { new(0, 0, 16, 16), new(1900, 1060, 16, 16) };
        DirtyRegion.Coalesce(distant);
        Assert.Equal(2, distant.Count);
    }
}
