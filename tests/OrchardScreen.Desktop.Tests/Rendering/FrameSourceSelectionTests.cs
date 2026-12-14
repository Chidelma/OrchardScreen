using OrchardScreen.Client;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class FrameSourceSelectionTests
{
    [Fact]
    public void RetainedVideoKeepsItsCapturedRegionWhenTheNewTargetHasTheSameSize()
    {
        var video = new PresentationRegion(new(3840, 600, 3840, 2400), 1920, 1200, 130);
        var next = video with { Pixels = new(0, 0, 3840, 2400), DisplayId = 131 };
        Assert.Equal(video, FrameSourceSelection.CanvasRegion(next, video.PixelSize, video, receivingVideo: false));
        Assert.Equal(next, FrameSourceSelection.CanvasRegion(next, video.PixelSize, video, receivingVideo: true));
    }

    [Fact]
    public void FirstVideoCanvasBecomesVisibleOnlyAfterItsLastStrip()
    {
        var selection = new FrameSourceSelection(new object());

        Assert.Equal(VideoCanvasUse.Accumulate, selection.SelectVideoCanvas(receivingVideo: true, complete: false));
        Assert.Equal(VideoCanvasUse.Present, selection.SelectVideoCanvas(receivingVideo: true, complete: true));
        Assert.Equal(VideoCanvasUse.Discard, selection.SelectVideoCanvas(receivingVideo: false, complete: false));
    }

    [Fact]
    public void LastCompleteVideoCanvasStaysVisibleUntilTheReplacementFramebufferIsComplete()
    {
        object original = new(), replacement = new();
        var selection = new FrameSourceSelection(original);

        selection = selection.FramebufferUpdated(original, complete: true);
        Assert.Equal(VideoCanvasUse.Present, selection.SelectVideoCanvas(receivingVideo: false, complete: true));
        selection = selection.FramebufferUpdated(replacement, complete: false);
        Assert.Equal(VideoCanvasUse.Present, selection.SelectVideoCanvas(receivingVideo: false, complete: true));

        // The renderer may already have taken the previous batch when the reader completes the frame.
        var previousBatch = selection;
        selection = selection.FramebufferUpdated(replacement, complete: true);
        Assert.Equal(VideoCanvasUse.Present, previousBatch.SelectVideoCanvas(receivingVideo: false, complete: true));
        Assert.Equal(VideoCanvasUse.Discard, selection.SelectVideoCanvas(receivingVideo: false, complete: true));
        Assert.Equal(VideoCanvasUse.Present, selection.SelectVideoCanvas(receivingVideo: true, complete: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AResizedFramebufferKeepsTheLastCompleteCanvasWhileTheNewFrameIsPartial(bool receivingVideo)
    {
        var selection = new FrameSourceSelection(new object());

        selection = selection.FramebufferUpdated(new object(), complete: false);
        Assert.Equal(VideoCanvasUse.Present, selection.SelectVideoCanvas(receivingVideo, complete: true));
    }
}
