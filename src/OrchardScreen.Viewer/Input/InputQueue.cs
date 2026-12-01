using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Viewer.Input;

// The Mac's Screen Sharing agent turns each RFB scroll press into a continuous 1-pixel scroll with
// no acceleration (measured live), so one step here is one pixel. A notch scrolls about 33 px per
// configured Windows line, about what a Windows browser scrolls. Touchpad deltas scale the same way.
internal struct WheelAccumulator
{
    private const int PixelsPerThreeLines = 100;
    private long remainder; // in 1/360 px

    public int Add(int delta, int lines)
    {
        if (delta == 0 || lines <= 0) return 0;
        if (Math.Sign(delta) != Math.Sign(remainder)) remainder = 0;
        remainder += (long)delta * lines * PixelsPerThreeLines;
        int steps = (int)(remainder / (120 * 3));
        remainder %= 120 * 3;
        return steps;
    }
}

internal enum InputKind { Key, Move, Pointer, Wheel, End }
internal readonly record struct InputMessage(InputKind Kind, int X, int Y, PointerButtons Buttons, uint Symbol, bool Down)
{
    public long Enqueued { get; init; }
    public WheelGesture? WheelPress { get; init; }
    public bool RefreshDragPosition { get; init; }
    /// <summary>The number of one-pixel steps in this scroll batch.</summary>
    public int Steps { get; init; }

    public static InputMessage Key(uint symbol, bool down) => new(InputKind.Key, 0, 0, 0, symbol, down);
    public static InputMessage Pointer(int x, int y, PointerButtons buttons, bool move = false) =>
        new(move ? InputKind.Move : InputKind.Pointer, x, y, buttons, 0, false);
    public static InputMessage Wheel(int x, int y, PointerButtons buttons, int steps) =>
        new(InputKind.Wheel, x, y, buttons, 0, false) { Steps = steps };
}

// All transitions share one FIFO. Only a consecutive run of moves, or of matching wheel steps, can collapse.
internal sealed class InputQueue(bool measure = false)
{
    private readonly LinkedList<InputMessage> pending = [];
    private readonly SemaphoreSlim available = new(0);

    public void Add(InputMessage message)
    {
        lock (pending)
        {
            if (measure) message = message with { Enqueued = Stopwatch.GetTimestamp() };
            if (message.Kind == InputKind.Move && pending.Last is { Value.Kind: InputKind.Move } last)
                last.Value = message;
            else
            {
                pending.AddLast(message);
                available.Release();
            }
        }
    }

    public void Wheel(int x, int y, PointerButtons held, bool horizontal, int steps, WheelGesture? gesture = null,
        bool refreshDragPosition = false)
    {
        if (steps == 0) return;
        var bit = horizontal ? (steps > 0 ? PointerButtons.ScrollRight : PointerButtons.ScrollLeft) :
            (steps > 0 ? PointerButtons.ScrollUp : PointerButtons.ScrollDown);
        var message = InputMessage.Wheel(x, y, held | bit, Math.Abs(steps)) with
        {
            WheelPress = gesture,
            RefreshDragPosition = refreshDragPosition
        };
        lock (pending)
        {
            // Steps that pile up behind a write join the waiting run, so a fast spin costs one write.
            if (pending.Last is { Value: { Kind: InputKind.Wheel } last } node && last.X == x && last.Y == y &&
                last.Buttons == message.Buttons && last.WheelPress == gesture && last.RefreshDragPosition == refreshDragPosition)
                node.Value = last with { Steps = last.Steps + message.Steps };
            else Add(message);
        }
    }

    public async ValueTask<InputMessage> Next()
    {
        await available.WaitAsync().ConfigureAwait(false);
        lock (pending)
        {
            var message = pending.First!.Value;
            pending.RemoveFirst();
            return message;
        }
    }
}
