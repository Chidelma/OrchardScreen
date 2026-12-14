using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Input;

internal enum PointerChange { Pressed, Moved, Released }
internal enum PointerAction { Ignore, Focus, Capture, Forward, Cancel }

internal sealed class PointerState
{
    private enum LeftDrag { None, Pressed, Moved }

    public uint? Captured { get; private set; }
    public PointerButtons Buttons { get; private set; }
    public bool RefreshDragPosition => leftDrag == LeftDrag.Moved;
    private LeftDrag leftDrag;
    private int lastX, lastY;
    private PresentationRegion lastRegion;

    public PointerAction Route(PointerChange change, uint id, PointerButtons physicalButtons,
        bool inside, bool foreground, bool inControl)
    {
        if (Captured is { } owner)
        {
            if (owner != id) return PointerAction.Ignore;
            if (!inControl || !foreground || (!inside && physicalButtons == 0)) return PointerAction.Cancel;
            return inside ? PointerAction.Forward : PointerAction.Ignore;
        }
        if (change == PointerChange.Pressed && physicalButtons != 0)
        {
            if (!inControl || !foreground) return PointerAction.Focus;
            return inside ? PointerAction.Capture : PointerAction.Ignore;
        }
        // A button that was already down on entry belongs to another target.
        return change == PointerChange.Moved && physicalButtons == 0 && inside && foreground && inControl
            ? PointerAction.Forward : PointerAction.Ignore;
    }

    public InputMessage Forward(uint id, int x, int y, PointerButtons next, PresentationRegion region = default)
    {
        var message = InputMessage.Pointer(x, y, next, move: Buttons == next) with { Region = region };
        // A second button disqualifies this contact until a fresh left press.
        if (next != PointerButtons.Left) leftDrag = LeftDrag.None;
        else if (Buttons == PointerButtons.None) leftDrag = LeftDrag.Pressed;
        else if (leftDrag == LeftDrag.Pressed && (x != lastX || y != lastY)) leftDrag = LeftDrag.Moved;
        Captured = next == 0 ? null : id;
        Buttons = next;
        (lastX, lastY) = (x, y);
        lastRegion = region;
        return message;
    }

    public InputMessage? Cancel() => Captured is { } id ? Forward(id, lastX, lastY, 0, lastRegion) : null;

    // A captured drag owns its remote buttons even when a wheel sample omits the physical mask.
    // With no capture, a held physical button belongs to a focus click or an external drag.
    public PointerButtons? WheelButtons(bool inControl, bool foreground, PointerButtons physicalButtons)
        => inControl && foreground && (Captured.HasValue || physicalButtons == 0) ? Buttons : null;
}
