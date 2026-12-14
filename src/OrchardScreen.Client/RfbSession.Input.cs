namespace OrchardScreen.Client;

// Live Mac (pending a right-click check in the viewer): mask bit 1 is the right button and bit 2
// the middle one, in Quartz button order, not RFC 6143's X11 order.
[Flags]
public enum PointerButtons : byte
{
    None = 0, Left = 1, Right = 2, Middle = 4,
    // Direction flags accepted by the button-mask overloads.
    ScrollUp = 8, ScrollDown = 16, ScrollLeft = 32, ScrollRight = 64
}

/// <summary>Discrete lines or Quartz scroll points. Retina scaling applies only to the event position.</summary>
public enum ScrollUnit { Lines, Pixels }

public sealed partial class RfbSession
{
    private readonly record struct HeldPointer(GlobalPoint Point, int X, int Y, bool Drag);
    private HeldPointer? heldGlobal;

    /// <summary>Send an X11 keysym transition. Input may be sent concurrently with the reader.</summary>
    public ValueTask SendKeyAsync(uint keysym, bool down, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("KeyEvent", Messages.KeyEvent(keysym, down), ct);
    }

    private const PointerButtons WheelDirections = PointerButtons.ScrollUp | PointerButtons.ScrollDown |
        PointerButtons.ScrollLeft | PointerButtons.ScrollRight;

    /// <summary>Send logical desktop coordinates and the complete button state.
    /// A scroll direction in the mask adds a one-point scroll at that position.</summary>
    public ValueTask SendPointerAsync(int x, int y, PointerButtons buttons, CancellationToken ct = default, PresentationRegion? region = null)
    {
        EnsureReady();
        lock (lifetime)
        {
            (x, y) = PointerPixels(x, y, region, out _);
            return SendPointerPixels(x, y, buttons, ct);
        }
    }

    private ValueTask SendPointerPixels(int x, int y, PointerButtons buttons, CancellationToken ct)
    {
        var pointer = Messages.PointerEvent(x, y, buttons & ~WheelDirections);
        int dx = (buttons.HasFlag(PointerButtons.ScrollRight) ? 1 : 0) - (buttons.HasFlag(PointerButtons.ScrollLeft) ? 1 : 0);
        int dy = (buttons.HasFlag(PointerButtons.ScrollUp) ? 1 : 0) - (buttons.HasFlag(PointerButtons.ScrollDown) ? 1 : 0);
        if (dx == 0 && dy == 0) return io.Send("PointerEvent", pointer, ct);
        return io.Send("PointerEvent", pointer, ct, ("ScrollEvent", Messages.ScrollEvent(x, y, -dx, dy, pixels: true)));
    }

    public ValueTask SendDragPointerAsync(int x, int y, PointerButtons buttons, CancellationToken ct = default, PresentationRegion? region = null)
    {
        EnsureReady();
        if (buttons is not (PointerButtons.None or PointerButtons.Left)) throw new ArgumentOutOfRangeException(nameof(buttons));
        lock (lifetime)
        {
            (x, y) = PointerPixels(x, y, region, out _);
            return io.SendEncryptedPointer(x, y, buttons, ct);
        }
    }

    /// <summary>Scroll the given number of points in the direction specified by the mask.</summary>
    public ValueTask SendScrollAsync(int x, int y, PointerButtons buttons, int steps, CancellationToken ct = default, PresentationRegion? region = null)
        => SendScrollAsync(x, y, buttons, steps, refreshDragPosition: false, ct, region);

    public ValueTask SendScrollAsync(int x, int y, PointerButtons buttons, int steps, bool refreshDragPosition, CancellationToken ct, PresentationRegion? region = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps);
        var (dx, dy) = ScrollDirection(buttons, steps);
        return SendScroll(x, y, buttons & ~WheelDirections, dx, dy, ScrollUnit.Pixels, refreshDragPosition,
            setButtons: true, ct, region);
    }

    private static (int X, int Y) ScrollDirection(PointerButtons buttons, int steps) => (buttons & WheelDirections) switch
    {
        PointerButtons.ScrollUp => (0, steps),
        PointerButtons.ScrollDown => (0, -steps),
        PointerButtons.ScrollLeft => (-steps, 0),
        PointerButtons.ScrollRight => (steps, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(buttons), "Expected one scroll direction.")
    };

    /// <summary>Send one two-axis scroll at a logical desktop position. Positive X scrolls right and
    /// positive Y scrolls up. The held buttons describe the current drag. The scroll preserves them.</summary>
    public ValueTask SendScrollAsync(int x, int y, PointerButtons held, int deltaX, int deltaY, ScrollUnit unit,
        bool refreshDragPosition = false, CancellationToken ct = default, PresentationRegion? region = null)
        => SendScroll(x, y, held, deltaX, deltaY, unit, refreshDragPosition, setButtons: false, ct, region);

    private ValueTask SendScroll(int x, int y, PointerButtons held, int deltaX, int deltaY, ScrollUnit unit,
        bool refreshDragPosition, bool setButtons, CancellationToken ct, PresentationRegion? picture)
    {
        lock (lifetime)
        {
            (x, y) = PointerPixels(x, y, picture, out var region);
            return SendScrollPixels(x, y, held, deltaX, deltaY, unit, refreshDragPosition, setButtons, ct, region);
        }
    }

    private ValueTask SendScrollPixels(int x, int y, PointerButtons held, int deltaX, int deltaY, ScrollUnit unit,
        bool refreshDragPosition, bool setButtons, CancellationToken ct, PresentationRegion region)
    {
        EnsureReady();
        if ((held & ~(PointerButtons.Left | PointerButtons.Middle | PointerButtons.Right)) != 0)
            throw new ArgumentOutOfRangeException(nameof(held));
        if (unit is not (ScrollUnit.Lines or ScrollUnit.Pixels)) throw new ArgumentOutOfRangeException(nameof(unit));
        if (deltaX == int.MinValue) throw new ArgumentOutOfRangeException(nameof(deltaX));
        if (deltaX == 0 && deltaY == 0) return ValueTask.CompletedTask;
        // Quartz axis 2 is positive to the left. The event location uses backing pixels in both modes.
        bool dragging = refreshDragPosition && held == PointerButtons.Left;
        // A browser animates discrete line scrolls beyond the drag-position update. Use the same
        // point distance as a continuous event so the selection follows the scrolled content.
        var scroll = Messages.ScrollEvent(x, y, -deltaX, deltaY, unit == ScrollUnit.Pixels, continuous: dragging);
        if (dragging)
        {
            // Refresh the stationary selection with the left button down, then return to its real position.
            var pixels = region.Pixels;
            int adjacentX = pixels.X + AdjacentPixel(x - pixels.X, region.LogicalWidth, pixels.Width);
            int adjacentY = adjacentX == x ? pixels.Y + AdjacentPixel(y - pixels.Y, region.LogicalHeight, pixels.Height) : y;
            if (adjacentX != x || adjacentY != y)
            {
                byte[] atPointer = Messages.PointerEvent(x, y, held);
                return io.SendBatch("ScrollEvent and drag motion",
                    [scroll, atPointer, Messages.PointerEvent(adjacentX, adjacentY, held), atPointer], ct);
            }
        }
        // The button-mask overload also sets the complete physical button state after scrolling.
        if (setButtons) return io.Send("ScrollEvent", scroll, ct, ("PointerEvent", Messages.PointerEvent(x, y, held)));
        return io.Send("ScrollEvent", scroll, ct);
    }

    private (int X, int Y) PointerPixels(int x, int y, PresentationRegion? picture, out PresentationRegion wire)
    {
        var layout = DesktopLayout;
        wire = picture ?? layout.FramebufferRegion;
        if (wire.DisplayId is not { } id) return wire.PointerPixels(x, y);
        if ((uint)x >= wire.LogicalWidth) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= wire.LogicalHeight) throw new ArgumentOutOfRangeException(nameof(y));
        // Keep the last bounds for unplugged displays until queued input for their pictures drains.
        if (!lastDisplayBounds.TryGetValue(id, out var source))
            throw new ArgumentException($"Unknown display {id}.", nameof(picture));
        var point = new GlobalPoint(source.X + x * (double)source.Width / wire.LogicalWidth,
            source.Y + y * (double)source.Height / wire.LogicalHeight);
        if (layout.Find(selectedDisplayId) is not { } selected)
            return layout.GlobalToWire(point, out wire);
        var bounds = selected.GlobalBounds;
        wire = selected.Id == layout.SelectedDisplayId ? layout.FramebufferRegion :
            new(new(0, 0, selected.ScaledBounds.Width, selected.ScaledBounds.Height), bounds.Width, bounds.Height, selected.Id);
        var pixels = wire.Pixels;
        return ((int)Math.Clamp(Math.Floor((point.X - bounds.X) * pixels.Width / bounds.Width), 0, pixels.Width - 1),
            (int)Math.Clamp(Math.Floor((point.Y - bounds.Y) * pixels.Height / bounds.Height), 0, pixels.Height - 1));
    }

    private ValueTask ReleaseGlobal(GlobalPoint point, HeldPointer held, CancellationToken ct, bool encrypted = false)
    {
        var layout = DesktopLayout;
        var (x, y) = layout.DisplayAt(point) != null ? layout.GlobalToWire(point) : (held.X, held.Y);
        heldGlobal = null;
        return encrypted || held.Drag ? io.SendEncryptedPointer(x, y, PointerButtons.None, ct)
            : SendPointerPixels(x, y, PointerButtons.None, ct);
    }

    private (int X, int Y) GlobalPixels(GlobalPoint point, out PresentationRegion region)
    {
        EnsureReady();
        var layout = DesktopLayout;
        if (selectedDisplayId.HasValue) throw new InvalidOperationException("Global pointer input requires combined displays.");
        return layout.GlobalToWire(point, out region);
    }

    public ValueTask SendGlobalPointerAsync(GlobalPoint point, PointerButtons buttons, CancellationToken ct = default)
    {
        lock (lifetime)
        {
            EnsureReady();
            ct.ThrowIfCancellationRequested();
            ValueTask release = default;
            if (heldGlobal is { } held && (buttons == 0 || held.Drag && (buttons & PointerButtons.Left) == 0))
            {
                release = ReleaseGlobal(point, held, ct);
                if (buttons == 0) return release;
            }
            var (x, y) = GlobalPixels(point, out _);
            heldGlobal = buttons == 0 ? null : new(point, x, y, heldGlobal?.Drag == true);
            var send = SendPointerPixels(x, y, buttons, ct);
            return release.IsCompletedSuccessfully ? send : SentBoth(release, send);
        }
    }

    public ValueTask SendGlobalDragPointerAsync(GlobalPoint point, PointerButtons buttons, CancellationToken ct = default)
    {
        if (buttons is not (PointerButtons.None or PointerButtons.Left)) throw new ArgumentOutOfRangeException(nameof(buttons));
        lock (lifetime)
        {
            EnsureReady();
            ct.ThrowIfCancellationRequested();
            if (buttons == 0 && heldGlobal is { } held) return ReleaseGlobal(point, held, ct, encrypted: true);
            var (x, y) = GlobalPixels(point, out _);
            heldGlobal = buttons == 0 ? null : new(point, x, y, true);
            return io.SendEncryptedPointer(x, y, buttons, ct);
        }
    }

    public ValueTask SendGlobalScrollAsync(GlobalPoint point, PointerButtons held, int deltaX, int deltaY,
        ScrollUnit unit, bool refreshDragPosition = false, CancellationToken ct = default)
    {
        lock (lifetime)
        {
            var (x, y) = GlobalPixels(point, out var region);
            return SendScrollPixels(x, y, held, deltaX, deltaY, unit, refreshDragPosition, false, ct, region);
        }
    }

    private static int AdjacentPixel(int pixel, int logicalLength, int backingLength)
    {
        // Move by at least one Mac point and one representable wire pixel.
        if (logicalLength == 1 || backingLength == 1) return pixel;
        int step = (backingLength + logicalLength - 1) / logicalLength;
        return pixel + step < backingLength ? pixel + step : Math.Max(0, pixel - step);
    }
}
