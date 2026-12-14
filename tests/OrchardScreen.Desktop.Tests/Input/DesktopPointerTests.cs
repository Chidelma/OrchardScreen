using OrchardScreen.Client;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class DesktopPointerTests
{
    private static readonly DisplayLayout Layout = new(3840, 1800, 7680, 3000, uint.MaxValue, 0, [
        new(130, new(0, 0, 1920, 1200), new(3840, 600, 3840, 2400), 1),
        new(131, new(-1920, -600, 1920, 1200), new(0, 0, 3840, 2400), 0)
    ]);
    private readonly Viewport view = Viewport.Create(new(960, 700, 1, 1), Layout.SessionRegion(130, null),
        ScaleMode.Fit, 0, 0, (3840, 2400));

    [Fact]
    public void StartUsesPictureOrCenterThenMovesInGlobalPointsAcrossDisplays()
    {
        var pointer = new DesktopPointer();
        var bounds = Layout.Displays[0].GlobalBounds;
        Assert.Equal(new(960, 600), pointer.Start(bounds, view, 200, 0).Global);
        Assert.Equal(new(2, 100), pointer.Start(bounds, view, 1, 100).Global);
        double scale = bounds.Width / view.DrawWidth;
        Assert.Equal(new(-2, 100), pointer.Move(Layout, -2, 0, scale).Global);
        Assert.Equal(new(-1.5, 100), pointer.Move(Layout, 1, 0, 0.5).Global);
        Assert.Equal(new(-1920, -600), pointer.Move(Layout, -5000, -5000, scale).Global);
    }

    [Fact]
    public void StopReleasesHeldButtonsAtLastPointOnlyOnce()
    {
        var pointer = new DesktopPointer();
        pointer.Start(Layout.Displays[0].GlobalBounds, view, 480, 350);
        Assert.Equal(InputKind.Pointer, pointer.SetButtons(PointerButtons.Left).Kind);
        var drag = pointer.Move(Layout, -500, 0, 2);
        Assert.Equal(InputKind.DragMove, drag.Kind);
        Assert.True(pointer.DragMoved);
        var release = pointer.Stop();
        Assert.Equal(drag.Global, release!.Value.Global);
        Assert.Equal(PointerButtons.None, release.Value.Buttons);
        Assert.False(pointer.Active);
        Assert.Null(pointer.Stop());
    }

    [Fact]
    public void DelayedWarpUsesTheEventPositionAtCaptureDpi()
    {
        var warp = new PointerWarp(100.5, 50.25, 1.5, 1.25);
        Assert.False(warp.Matches(68, 40.2));
        Assert.True(warp.Matches(67, 40.2));
    }

    [Theory]
    [InlineData(PointerButtons.Right)]
    [InlineData(PointerButtons.Middle)]
    [InlineData(PointerButtons.Left | PointerButtons.Right)]
    public async Task OnlyLeftDragUsesTheDragPath(PointerButtons buttons)
    {
        var pointer = new DesktopPointer();
        pointer.Start(Layout.Displays[0].GlobalBounds, view, 480, 350);
        pointer.SetButtons(buttons);
        var move = pointer.Move(Layout, 10, 0, 1);
        Assert.Equal(InputKind.Move, move.Kind);
        Assert.Equal(buttons, move.Buttons);
        var queue = new InputQueue();
        queue.Add(move);
        queue.Add(pointer.Move(Layout, 10, 0, 1));
        queue.Add(pointer.SetButtons(0));
        Assert.Equal(pointer.Position, (await queue.Next()).Global);
        Assert.Equal(InputKind.Pointer, (await queue.Next()).Kind);
        Assert.False(pointer.DragMoved);
    }
}
