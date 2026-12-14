using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Linux;

internal sealed partial class RemoteView
{
    private const int WheelNotch = 120;
    // Linux desktops scroll three lines per wheel notch by default.
    private const int LinesPerNotch = 3;
    private readonly KeyboardState keys = new(LinuxKeyboard.Character);
    private readonly WheelAccumulator wheel = new();
    private readonly DispatcherTimer modifierTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private PointerButtons buttons;
    // Pressed while no picture took input, so never sent: left out until released, as on Windows.
    private PointerButtons ignored;
    private int lastX, lastY;
    private PresentationRegion lastRegion;

    public ModifierLayout Modifiers { get; set; }


    /// <summary>A viewer shortcut (Ctrl+Alt+Shift with F, M, G or P) that stays on this PC.</summary>
    public event Action<LocalCommand>? LocalCommand;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
        Pointer(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e) => Pointer(e);

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        e.Handled = true;
        Pointer(e);
        if (buttons == PointerButtons.None) e.Pointer.Capture(null);
    }

    private void Pointer(PointerEventArgs e)
    {
        if (sender is null) return;
        var point = e.GetCurrentPoint(this);
        var pressed = Buttons(point.Properties);
        ignored &= pressed;
        var view = InputView();
        if (view.Scale <= 0)
        {
            // No picture takes input, e.g. during a resize transition. A press already sent still gets its release
            // where the user aimed; a new press never reaches the Mac.
            ignored |= pressed & ~buttons;
            var kept = pressed & ~ignored;
            if (kept == buttons) return;
            sender.Queue.Add(InputMessage.Pointer(lastX, lastY, kept, move: false) with { Region = lastRegion });
            buttons = kept;
            return;
        }
        var next = pressed & ~ignored;
        // A held button keeps its drag on the Mac even outside the picture, so a release always arrives.
        bool held = next != PointerButtons.None || buttons != PointerButtons.None;
        if (!view.Map(point.Position.X, point.Position.Y, clamp: held, out int x, out int y)) return;
        if (next != buttons) keys.FlushModifiers(SendKey);
        sender.Queue.Add(InputMessage.Pointer(x, y, next, move: next == buttons) with { Region = view.Region });
        (buttons, lastX, lastY, lastRegion) = (next, x, y, view.Region);
    }

    private static PointerButtons Buttons(PointerPointProperties properties) =>
        (properties.IsLeftButtonPressed ? PointerButtons.Left : 0) |
        (properties.IsRightButtonPressed ? PointerButtons.Right : 0) |
        (properties.IsMiddleButtonPressed ? PointerButtons.Middle : 0);

    /// <summary>Avalonia gives wheel notches as ±1 and touchpad motion as fractions; positive X means left.
    /// The shared accumulator takes Windows-style deltas of 120 per notch, positive for up and right.</summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        e.Handled = true;
        if (sender is null) return;
        var position = e.GetPosition(this);
        var view = InputView();
        if (!view.Map(position.X, position.Y, clamp: false, out int x, out int y)) return;
        bool touchpad = e.Delta.X % 1 != 0 || e.Delta.Y % 1 != 0;
        var vertical = wheel.Add((int)Math.Round(e.Delta.Y * WheelNotch), LinesPerNotch, horizontal: false, touchpad);
        var horizontal = wheel.Add((int)Math.Round(-e.Delta.X * WheelNotch), LinesPerNotch, horizontal: true, touchpad);
        foreach (var scroll in new[] { vertical, horizontal })
            if (scroll is { } delta) sender.Queue.Add(InputMessage.Wheel(x, y, buttons, delta) with { Region = view.Region });
    }

    protected override void OnKeyDown(KeyEventArgs e) => Key(e, down: true);
    protected override void OnKeyUp(KeyEventArgs e) => Key(e, down: false);

    private void Key(KeyEventArgs e, bool down)
    {
        int code = KeyCodes.Set1(e.PhysicalKey);
        if (code == 0 || sender is null) return;
        e.Handled = true;
        if (keys.Change(code, down, Modifiers, SendKey, buttons != PointerButtons.None) is { } command) LocalCommand?.Invoke(command);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseInput();
    }

    /// <summary>Releases every key and button the Mac thinks is held, e.g. when the window loses focus.</summary>
    public void ReleaseInput()
    {
        keys.Blur(SendKey);
        wheel.Clear();
        if (buttons != PointerButtons.None && sender is not null)
            sender.Queue.Add(InputMessage.Pointer(lastX, lastY, PointerButtons.None) with { Region = lastRegion });
        buttons = PointerButtons.None;
    }

    /// <summary>Runs before Command+V reaches the Mac, so the latest Linux copy is there to paste.</summary>
    internal Func<CancellationToken, Task>? BeforePaste { get; set; }

    private void SendKey(uint symbol, bool down) => sender?.Queue.Add(InputMessage.Key(symbol, down,
        keys.IsPaste(symbol, down) ? BeforePaste : null));
}
