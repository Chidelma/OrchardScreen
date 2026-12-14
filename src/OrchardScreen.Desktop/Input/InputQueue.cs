using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Input;

internal readonly record struct WheelDelta(int X, int Y, ScrollUnit Unit);

internal sealed class WheelAccumulator
{
    private const int DeltaPerNotch = 120;
    // A native discrete line scroll on the Mac produces a point delta of ten.
    private const int PointsPerLine = 10;
    private readonly int[,] remainders = new int[2, 2];

    public void Clear() => Array.Clear(remainders);

    public WheelDelta? Add(int delta, int units, bool horizontal, bool touchpad)
    {
        ref int remainder = ref remainders[horizontal ? 1 : 0, touchpad ? 1 : 0];
        if (units <= 0) { remainder = 0; return null; }
        if (delta == 0) return null;
        if (Math.Sign(delta) != Math.Sign(remainder)) remainder = 0;
        bool discrete = !touchpad && delta % DeltaPerNotch == 0;
        int distance;
        if (discrete)
            distance = delta / DeltaPerNotch * units;
        else
        {
            long total = remainder + (long)delta * units * PointsPerLine;
            remainder = (int)(total % DeltaPerNotch);
            distance = (int)(total / DeltaPerNotch);
            if (distance == 0) return null;
        }
        var unit = discrete ? ScrollUnit.Lines : ScrollUnit.Pixels;
        return horizontal ? new(distance, 0, unit) : new(0, distance, unit);
    }
}

internal enum InputKind { Key, Move, Pointer, Wheel, DragEnter, DragMove, DragCancel, End }
internal readonly record struct InputMessage(InputKind Kind, int X, int Y, PointerButtons Buttons, uint Symbol, bool Down)
{
    public GlobalPoint? Global { get; init; }
    public PresentationRegion Region { get; init; }
    public bool RefreshDragPosition { get; init; }
    public WheelDelta Scroll { get; init; }
    public uint DragId { get; init; }
    public IReadOnlyList<DragItem> Items { get; init; } = [];
    internal bool PreservePosition { get; init; }

    public static InputMessage DragEnter(uint id, IReadOnlyList<DragItem> items) =>
        new(InputKind.DragEnter, 0, 0, 0, 0, false) { DragId = id, Items = items };
    public static InputMessage DragMove(int x, int y, PointerButtons buttons, bool preservePosition = false) =>
        new(InputKind.DragMove, x, y, buttons, 0, false) { PreservePosition = preservePosition };
    public static InputMessage DragCancel(uint id) => new(InputKind.DragCancel, 0, 0, 0, 0, false) { DragId = id };

    internal Task? Barrier { get; private init; }

    public static InputMessage Key(uint symbol, bool down, Func<CancellationToken, Task>? paste = null) =>
        new(InputKind.Key, 0, 0, 0, symbol, down) { Barrier = paste == null ? null : WaitForPaste(paste) };

    private static async Task WaitForPaste(Func<CancellationToken, Task> reconcile)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try { await reconcile(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
    }

    public static InputMessage Pointer(int x, int y, PointerButtons buttons, bool move = false) =>
        new(move ? InputKind.Move : InputKind.Pointer, x, y, buttons, 0, false);
    public static InputMessage Wheel(int x, int y, PointerButtons held, WheelDelta scroll,
        bool refreshDragPosition = false) =>
        new(InputKind.Wheel, x, y, held, 0, false) { Scroll = scroll, RefreshDragPosition = refreshDragPosition };
}

// All transitions share one FIFO. Only consecutive pointer moves can collapse.
internal sealed class InputQueue
{
    private readonly LinkedList<InputMessage> pending = [];
    private readonly SemaphoreSlim available = new(0);

    public void Add(InputMessage message)
    {
        lock (pending)
        {
            if (pending.Last is { } last && last.Value.Kind == message.Kind &&
                (message.Kind == InputKind.Move || message.Kind == InputKind.DragMove && last.Value.Buttons == message.Buttons
                    && !message.PreservePosition && !last.Value.PreservePosition))
                last.Value = message;
            else
            {
                pending.AddLast(message);
                available.Release();
            }
        }
    }

    public async ValueTask<InputMessage> Next()
    {
        await available.WaitAsync().ConfigureAwait(false);
        InputMessage message;
        lock (pending)
        {
            message = pending.First!.Value;
            pending.RemoveFirst();
        }
        if (message.Barrier != null) await message.Barrier.ConfigureAwait(false);
        return message;
    }
}
