using System.Diagnostics;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class ResizeTransitionTests
{
    private static readonly SurfaceSize Portrait = new(1000, 1600, 1, 1);
    private static readonly (int, int) Landscape = (1600, 1000), Tall = (1000, 1600);

    private static long Ms(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000);

    private static Viewport View((int Width, int Height) picture, SurfaceSize surface) =>
        Viewport.Create(surface, picture.Width, picture.Height, ScaleMode.Fit, 0, 0);

    // The window was landscape and showed the landscape picture, then the user dragged it to portrait.
    private static ResizeTransition Dragged(long now, bool animate = true)
    {
        var transition = new ResizeTransition();
        transition.Expect(now, animate);
        var letterboxed = View(Landscape, Portrait);
        var frame = transition.Next(now, Landscape, ready: true, letterboxed, ScaleMode.Fit);
        Assert.Equal((TransitionStage.None, true), (frame.Stage, frame.Capture));
        transition.Captured(Landscape, PictureRect.Of(letterboxed));
        return transition;
    }

    [Fact]
    public void NothingIsCapturedWithoutAResize()
    {
        var transition = new ResizeTransition();
        var frame = transition.Next(Ms(0), Landscape, ready: true, View(Landscape, Portrait), ScaleMode.Fit);
        Assert.Equal(new TransitionFrame(TransitionStage.None, new(0, 487, 1000, 625), 1, Capture: false, Animating: false), frame);
        Assert.False(transition.HasSnapshot);
    }

    [Fact]
    public void TheOldPictureHoldsUntilTheNewOneIsReady()
    {
        var transition = Dragged(Ms(0));

        var frame = transition.Next(Ms(300), Tall, ready: false, View(Tall, Portrait), ScaleMode.Fit);

        Assert.Equal(TransitionStage.Hold, frame.Stage);
        Assert.Equal(new PictureRect(0, 487, 1000, 625), frame.Rect);
        Assert.True(frame.Animating);
    }

    [Fact]
    public void TheOldPictureStretchesIntoTheNewOneWhileItFadesIn()
    {
        var transition = Dragged(Ms(0));
        var view = View(Tall, Portrait);
        transition.Next(Ms(300), Tall, ready: false, view, ScaleMode.Fit);

        var start = transition.Next(Ms(500), Tall, ready: true, view, ScaleMode.Fit);
        Assert.Equal((TransitionStage.Morph, new PictureRect(0, 487, 1000, 625), 0.0), (start.Stage, start.Rect, start.Opacity));

        var middle = transition.Next(Ms(625), Tall, ready: true, view, ScaleMode.Fit);
        Assert.Equal(TransitionStage.Morph, middle.Stage);
        Assert.Equal(0.875, middle.Opacity, 3);
        Assert.Equal(1000, middle.Rect.Width);
        Assert.Equal(625 + 975 * 0.875, middle.Rect.Height, 3);
        Assert.Equal(487 * 0.125, middle.Rect.Top, 3);

        var end = transition.Next(Ms(750), Tall, ready: true, view, ScaleMode.Fit);
        Assert.Equal(new TransitionFrame(TransitionStage.None, new(0, 0, 1000, 1600), 1, Capture: false, Animating: false), end);
        Assert.False(transition.HasSnapshot);
    }

    [Fact]
    public void ANewPictureThatNeverArrivesStopsTheHold()
    {
        var transition = Dragged(Ms(0));
        var view = View(Tall, Portrait);

        Assert.Equal(TransitionStage.Hold, transition.Next(Ms(100), Tall, ready: false, view, ScaleMode.Fit).Stage);
        Assert.Equal(TransitionStage.Hold, transition.Next(Ms(2000), Tall, ready: false, view, ScaleMode.Fit).Stage);
        Assert.Equal(TransitionStage.None, transition.Next(Ms(2100), Tall, ready: false, view, ScaleMode.Fit).Stage);
        Assert.False(transition.HasSnapshot);
    }

    [Fact]
    public void ReducedMotionHoldsButDoesNotMorph()
    {
        var transition = Dragged(Ms(0), animate: false);
        var view = View(Tall, Portrait);

        Assert.Equal(TransitionStage.Hold, transition.Next(Ms(100), Tall, ready: false, view, ScaleMode.Fit).Stage);
        Assert.Equal(TransitionStage.None, transition.Next(Ms(200), Tall, ready: true, view, ScaleMode.Fit).Stage);
    }

    [Fact]
    public void TheSnapshotIsDroppedWhenNoResizeCame()
    {
        var transition = Dragged(Ms(0));

        var frame = transition.Next(Ms(5000), Landscape, ready: true, View(Landscape, Portrait), ScaleMode.Fit);

        Assert.False(frame.Capture);
        Assert.False(transition.HasSnapshot);
    }

    [Fact]
    public void ActualSizeNeverAnimates()
    {
        var transition = Dragged(Ms(0));
        var view = Viewport.Create(Portrait, Tall.Item1, Tall.Item2, ScaleMode.Actual, 0, 0);

        var frame = transition.Next(Ms(300), Tall, ready: false, view, ScaleMode.Actual);

        Assert.Equal((TransitionStage.None, false), (frame.Stage, frame.Capture));
        Assert.False(transition.HasSnapshot);
    }

    [Fact]
    public void APictureThatIsNotReadyIsNeverCaptured()
    {
        var transition = new ResizeTransition();
        transition.Expect(Ms(0), animate: true);

        Assert.False(transition.Next(Ms(10), Landscape, ready: false, View(Landscape, Portrait), ScaleMode.Fit).Capture);
        Assert.True(transition.Next(Ms(20), Landscape, ready: true, View(Landscape, Portrait), ScaleMode.Fit).Capture);
    }

    [Fact]
    public void AVideoRestartAtTheSameSizeHoldsTheSnapshotThenFadesBackIn()
    {
        var transition = Dragged(Ms(0));
        var view = View(Landscape, Portrait);

        // The Mac restarts video; until it's back the viewer only has a stale framebuffer of the same size.
        var held = transition.Next(Ms(300), Landscape, ready: false, view, ScaleMode.Fit);
        Assert.Equal((TransitionStage.Hold, new PictureRect(0, 487, 1000, 625)), (held.Stage, held.Rect));

        var back = transition.Next(Ms(400), Landscape, ready: true, view, ScaleMode.Fit);
        Assert.Equal((TransitionStage.Morph, new PictureRect(0, 487, 1000, 625), 0.0), (back.Stage, back.Rect, back.Opacity));
        Assert.Equal(TransitionStage.None, transition.Next(Ms(650), Landscape, ready: true, view, ScaleMode.Fit).Stage);
    }

    [Fact]
    public void ASnapshotFromAnEarlierWindowSizeIsFittedToTheCurrentOne()
    {
        var transition = Dragged(Ms(0));
        var wider = new SurfaceSize(2000, 1600, 1, 1);

        var frame = transition.Next(Ms(300), Tall, ready: false, View(Tall, wider), ScaleMode.Fit);

        Assert.Equal(new PictureRect(0, 175, 2000, 1250), frame.Rect);
    }
}
