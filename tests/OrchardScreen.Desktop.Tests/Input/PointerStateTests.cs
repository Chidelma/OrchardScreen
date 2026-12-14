using OrchardScreen.Client;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Desktop.Tests;

public class PointerStateTests
{
    private const PointerButtons Left = PointerButtons.Left, Right = PointerButtons.Right;

    [Fact]
    public void RefreshDragPositionRequiresMotionAfterAPureLeftPress()
    {
        var pointer = new PointerState();
        pointer.Forward(1, 4, 5, Left);
        pointer.Forward(1, 4, 5, Left);
        Assert.False(pointer.RefreshDragPosition);
        pointer.Forward(1, 4, 6, Left);
        pointer.Forward(1, 4, 6, Left);
        Assert.True(pointer.RefreshDragPosition);

        pointer.Forward(1, 4, 6, Left | Right);
        Assert.False(pointer.RefreshDragPosition);
        pointer.Forward(1, 4, 6, Left);
        pointer.Forward(1, 7, 6, Left);
        Assert.False(pointer.RefreshDragPosition);
        pointer.Forward(1, 7, 6, 0);

        pointer.Forward(1, 4, 5, Left);
        pointer.Forward(1, 5, 5, Left);
        Assert.True(pointer.RefreshDragPosition);
        pointer.Cancel();
        Assert.False(pointer.RefreshDragPosition);
        pointer.Forward(1, 5, 5, Left);
        Assert.False(pointer.RefreshDragPosition);
        pointer.Forward(1, 6, 5, Left);
        pointer.Forward(1, 6, 5, 0);
        Assert.False(pointer.RefreshDragPosition);
    }

    [Fact]
    public void WheelDuringAnUnownedDragDoesNotBecomeAnUnmodifiedScroll()
    {
        var pointer = new PointerState();
        Assert.Null(pointer.WheelButtons(inControl: true, foreground: true, PointerButtons.Left));
    }

    [Fact]
    public void BackgroundWindowWithLogicalFocusDoesNotScrollTheMac()
    {
        var pointer = new PointerState();
        Assert.Null(pointer.WheelButtons(inControl: true, foreground: false, PointerButtons.None));
    }

    [Fact]
    public void FocusClickAndFailedCaptureLeaveTheDragWithItsOriginalTarget()
    {
        var pointer = new PointerState();
        Assert.Equal(PointerAction.Focus, pointer.Route(PointerChange.Pressed, 1, Left, true, true, false));
        Assert.Equal(PointerAction.Ignore, pointer.Route(PointerChange.Moved, 1, Left, true, true, true));
        Assert.Equal(PointerAction.Ignore, pointer.Route(PointerChange.Released, 1, 0, true, true, true));

        // A capture request stays tentative until the UI confirms CapturePointer succeeded.
        Assert.Equal(PointerAction.Capture, pointer.Route(PointerChange.Pressed, 1, Left, true, true, true));
        Assert.Null(pointer.Captured);
        Assert.Equal(PointerAction.Ignore, pointer.Route(PointerChange.Moved, 1, Left | Right, true, true, true));
        Assert.Null(pointer.WheelButtons(true, true, Left));
        Assert.Equal(PointerButtons.None, pointer.WheelButtons(true, true, PointerButtons.None));
    }

    [Fact]
    public void CapturedDragKeepsEveryOwnedButtonAcrossWheelAndEndsOnLastRelease()
    {
        var pointer = new PointerState();
        Assert.Equal(PointerAction.Capture, pointer.Route(PointerChange.Pressed, 1, Left, true, true, true));
        Assert.Equal(InputMessage.Pointer(2, 3, Left), pointer.Forward(1, 2, 3, Left));
        Assert.Equal(PointerAction.Ignore, pointer.Route(PointerChange.Released, 2, 0, true, true, true));
        Assert.Equal(Left, pointer.WheelButtons(true, true, 0));
        // WinUI can deliver secondary button transitions through PointerMoved.
        Assert.Equal(PointerAction.Forward, pointer.Route(PointerChange.Moved, 1, Left | Right, true, true, true));
        Assert.Equal(InputMessage.Pointer(4, 5, Left | Right), pointer.Forward(1, 4, 5, Left | Right));
        Assert.Equal(Left | Right, pointer.WheelButtons(true, true, Left));
        Assert.Equal(InputMessage.Pointer(4, 5, Right), pointer.Forward(1, 4, 5, Right));
        Assert.Equal(1u, pointer.Captured);
        Assert.Equal(InputMessage.Pointer(6, 7, 0), pointer.Forward(1, 6, 7, 0));
        Assert.Null(pointer.Captured);
        Assert.Null(pointer.Cancel());
    }

    [Fact]
    public void ReleaseDuringResizeUsesTheLastMappedPositionOnce()
    {
        var pointer = new PointerState();
        pointer.Forward(1, 2, 3, Left);
        Assert.Equal(InputMessage.Pointer(9, 10, Left, move: true), pointer.Forward(1, 9, 10, Left));
        Assert.Equal(PointerAction.Cancel, pointer.Route(PointerChange.Released, 1, 0, false, true, true));
        Assert.Equal(InputMessage.Pointer(9, 10, 0), pointer.Cancel());
        Assert.Null(pointer.Cancel());
    }
}
