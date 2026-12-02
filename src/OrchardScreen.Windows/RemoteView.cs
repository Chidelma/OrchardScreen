using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Windows.Input;
using OrchardScreen.Windows.Rendering;
using WinRT;

namespace OrchardScreen.Windows;

public sealed partial class RemoteView : UserControl
{
    private sealed partial class PictureSurface : Grid
    {
        public void SetCursor(InputCursor? cursor) => ProtectedCursor = cursor;
    }

    private readonly SwapChainPanel panel = new();
    private readonly PictureSurface picture = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly ScrollBar horizontal = new() { Orientation = Orientation.Horizontal, IsTabStop = false };
    private readonly ScrollBar vertical = new() { Orientation = Orientation.Vertical, IsTabStop = false };
    private readonly TextBlock renderError = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Colors.White), IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly CursorCache cursors = new();
    private readonly KeyboardState keys = new(WindowKeyboard.Character);
    private readonly DispatcherQueueTimer modifierTimer;
    private readonly Queue<(int Code, bool Down)> rawKeys = new();
    private bool drainScheduled;
    private RenderLoop? renderer;
    private PerfLog? perfLog;
    private SessionMetrics? metrics;
    private InputSender? sender;
    private WindowKeyboard? keyboard;
    private RfbSession? session;
    private Action<CursorShape>? cursorHandler;
    private ScaleMode scale;
    private ModifierLayout modifiers;
    private bool systemKeys, updatingBars, released;
    private readonly PointerState pointer = new();
    private InputCursor? remoteCursor;
    private bool showingRemote;
    private readonly WheelAccumulator wheel = new();

    public event EventHandler<LocalCommand>? LocalCommand;
    internal event Action? ViewportChanged;

    // Scrollbars in Actual size change the panel's dimensions. Match the entire remote view.
    internal DesktopSize? WindowDesktop => DesktopSize.Match(ActualWidth, ActualHeight,
        panel.CompositionScaleX, panel.CompositionScaleY);
    internal SurfaceSize WindowViewport => SurfaceSize.FromDips(ActualWidth, ActualHeight,
        panel.CompositionScaleX, panel.CompositionScaleY);

    public ScaleMode ScaleMode
    {
        get => scale;
        set { scale = value; UpdateView(); }
    }

    public ModifierLayout Modifiers
    {
        get => modifiers;
        set
        {
            if (modifiers == value) return;
            DrainKeys();
            keys.Release(SendKey);
            modifiers = value;
        }
    }

    public bool CaptureSystemKeys
    {
        get => systemKeys;
        set { systemKeys = value; if (keyboard is not null) keyboard.CaptureSystemKeys = value; }
    }

    public RemoteView()
    {
        modifierTimer = DispatcherQueue.CreateTimer();
        modifierTimer.Interval = TimeSpan.FromMilliseconds(250);
        modifierTimer.IsRepeating = false;
        modifierTimer.Tick += (_, _) => keys.FlushModifiers(SendKey);
        keys.PrefixTimerChanged += restart =>
        {
            modifierTimer.Stop();
            if (restart) modifierTimer.Start();
        };
        IsTabStop = true;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        var grid = new Grid { Background = new SolidColorBrush(Colors.Black) };
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new());
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(horizontal, 1);
        Grid.SetColumn(vertical, 1);
        grid.Children.Add(panel);
        grid.Children.Add(picture);
        grid.Children.Add(renderError);
        grid.Children.Add(horizontal);
        grid.Children.Add(vertical);
        Content = grid;
        horizontal.Visibility = vertical.Visibility = Visibility.Collapsed;
        horizontal.ValueChanged += (_, _) => UpdateView();
        vertical.ValueChanged += (_, _) => UpdateView();
        panel.SizeChanged += (_, _) => UpdateView();
        SizeChanged += (_, _) => ViewportChanged?.Invoke();
        panel.CompositionScaleChanged += (_, _) => { UpdateView(); ViewportChanged?.Invoke(); };
        Loaded += (_, _) => { SetupKeyboard(); UpdateView(); ViewportChanged?.Invoke(); };
        Unloaded += (_, _) => Detach();
        GotFocus += (_, _) => UpdateFocus();
        LostFocus += (_, _) => UpdateFocus();
        picture.PointerPressed += (_, e) => PointerChanged(e, PointerChange.Pressed);
        picture.PointerMoved += (_, e) => PointerChanged(e, PointerChange.Moved);
        picture.PointerReleased += (_, e) => PointerChanged(e, PointerChange.Released);
        picture.PointerWheelChanged += WheelChanged;
        picture.PointerCaptureLost += (_, e) => { if (pointer.Captured == e.Pointer.PointerId) ReleasePointer(); };
        picture.PointerCanceled += (_, e) => { if (pointer.Captured == e.Pointer.PointerId) ReleasePointer(); };
    }

    public void Attach(RfbSession session) => Attach(session, () => null, () => null);

    internal SessionMetrics? Attach(RfbSession session, Func<PerfLog?> createLog, Func<SessionMetrics?> createMetrics)
    {
        ArgumentNullException.ThrowIfNull(session);
        Detach();
        this.session = session;
        try
        {
            perfLog = createLog();
            metrics = createMetrics();
            AttachScreen(session);
            return metrics;
        }
        catch
        {
            Detach();
            throw;
        }
    }

    private void AttachScreen(RfbSession session)
    {
        if (perfLog is not null) session.UpdateMeasured += perfLog.Counters.Update;
        released = false;
        var ui = DispatcherQueue;
        var loop = new RenderLoop(session, perfLog, metrics, () => ui.TryEnqueue(() => renderer?.BindOnUI(SetSwapChain)),
            () => ui.TryEnqueue(UpdateView),
            ex => ui.TryEnqueue(() =>
            {
                if (this.session != session) return;
                renderError.Text = ex.Message;
                renderError.Visibility = Visibility.Visible;
            }));
        renderer = loop;
        sender = new InputSender(session, perfLog?.Counters);
        cursorHandler = shape => ui.TryEnqueue(() =>
        {
            if (renderer != loop) return;
            remoteCursor = cursors.Get(shape);
            if (showingRemote) picture.SetCursor(remoteCursor);
        });
        session.CursorChanged += cursorHandler;
        SetupKeyboard();
        UpdateView();
    }

    public void Detach()
    {
        if (session is not { } previous) return;
        session = null;

        // Dispose every resource acquired so far, including when unbinding the panel fails.
        using var oldCursors = cursors;
        using var oldMetrics = metrics;
        metrics = null;
        using var oldLog = perfLog;
        perfLog = null;
        using var oldRenderer = renderer;
        renderer = null;
        using var oldSender = sender;

        if (oldLog is not null) previous.UpdateMeasured -= oldLog.Counters.Update;
        previous.CursorChanged -= cursorHandler;
        cursorHandler = null;
        try
        {
            keyboard?.Dispose();
            keyboard = null;
            Blur(); // The sender still accepts key and button releases here.
        }
        finally
        {
            sender = null;
            if (oldRenderer is not null) SetSwapChain(0);
        }
        renderError.Visibility = Visibility.Collapsed;
        remoteCursor = null;
        showingRemote = false;
        picture.SetCursor(null);
        UpdateView();
    }

    private unsafe void SetSwapChain(nint chain)
    {
        var native = ((IWinRTObject)panel).NativeObject;
        var iid = new Guid("63aad0b8-7c24-40ff-85a8-640d944cc325");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native.ThisPtr, in iid, out var panelNative));
        try
        {
            // Microsoft.UI.Xaml.Media.DXInterop.ISwapChainPanelNative : IUnknown
            var set = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)panelNative)[3];
            Marshal.ThrowExceptionForHR(set(panelNative, chain));
        }
        finally { Marshal.Release(panelNative); }
    }

    private Viewport PresentedView => renderer?.PresentedView ?? default;

    private Viewport InputView
    {
        get
        {
            var view = PresentedView;
            // During a display change the Mac can switch input bounds before the next Present.
            return session is not null && session.InputSize == (view.InputWidth, view.InputHeight) ? view : default;
        }
    }

    private void UpdateView()
    {
        if (updatingBars) return;
        updatingBars = true;
        try
        {
            var size = SurfaceSize.FromDips(panel.ActualWidth, panel.ActualHeight,
                panel.CompositionScaleX, panel.CompositionScaleY);
            var view = PresentedView;
            // Consider the space freed by both scrollbars when a smaller source takes over.
            var available = SurfaceSize.FromDips(ActualWidth, ActualHeight, size.DpiX, size.DpiY);
            bool scroll = scale == ScaleMode.Actual &&
                (view.SourceWidth > available.Width || view.SourceHeight > available.Height);
            ConfigureBar(horizontal, scroll ? view.SourceWidth : 0, size.Width);
            ConfigureBar(vertical, scroll ? view.SourceHeight : 0, size.Height);
            renderer?.SetSurface(size, scale, horizontal.Value, vertical.Value);
        }
        finally { updatingBars = false; }
    }

    private static void ConfigureBar(ScrollBar bar, int source, int surface)
    {
        bar.Maximum = Math.Max(0, source - surface);
        bar.ViewportSize = surface;
        bar.LargeChange = Math.Max(1, surface * 0.9);
        bar.Visibility = bar.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetupKeyboard()
    {
        if (session is null || XamlRoot is null || keyboard is not null) return;
        var hwnd = Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        keyboard = new(hwnd, EnqueueKey, active =>
        {
            if (active) UpdateFocus();
            else { keyboard?.Focus(false); Blur(); }
        }, Blur) { CaptureSystemKeys = systemKeys };
        UpdateFocus();
    }

    private void UpdateFocus()
    {
        bool focused = XamlRoot is not null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), this);
        keyboard?.Focus(focused && !released);
        if (focused) keys.CapsLock = WindowKeyboard.CapsLockOn;
        if (!focused) { released = false; Blur(); }
    }

    private void EnqueueKey(int code, bool down)
    {
        rawKeys.Enqueue((code, down));
        if (drainScheduled) return;
        drainScheduled = true;
        DispatcherQueue.TryEnqueue(DrainKeys);
    }

    private void DrainKeys()
    {
        drainScheduled = false;
        while (rawKeys.TryDequeue(out var k))
        {
            var command = keys.Change(k.Code, k.Down, modifiers, SendKey, pointer.Buttons != 0);
            if (command is { } action)
            {
                if (action == global::OrchardScreen.Viewer.Input.LocalCommand.ReleaseInput)
                {
                    released = true;
                    keyboard?.Focus(false);
                    ClearInput();
                }
                var owner = sender;
                DispatcherQueue.TryEnqueue(() => { if (owner == sender) LocalCommand?.Invoke(this, action); });
            }
        }
    }

    private void SendKey(uint symbol, bool down) => sender?.Queue.Add(InputMessage.Key(symbol, down));

    private void Blur()
    {
        DrainKeys();
        ClearInput();
    }

    private void ClearInput()
    {
        rawKeys.Clear();
        keys.Blur(SendKey);
        ReleasePointer();
        wheel.Clear();
    }

    private void ReleasePointer()
    {
        if (pointer.Cancel() is not { } release) return;
        sender?.Queue.Add(release);
        picture.ReleasePointerCaptures();
    }

    /// <summary>The view has focus and the keyboard was not released with the local shortcut.</summary>
    private bool InControl => !released && XamlRoot is not null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), this);

    private void ShowRemoteCursor(bool remote)
    {
        if (remote == showingRemote) return;
        showingRemote = remote;
        picture.SetCursor(remote ? remoteCursor : null);
    }

    private static PointerButtons PressedButtons(PointerPointProperties p) =>
        (p.IsLeftButtonPressed ? PointerButtons.Left : 0) | (p.IsMiddleButtonPressed ? PointerButtons.Middle : 0) |
        (p.IsRightButtonPressed ? PointerButtons.Right : 0);

    private void PointerChanged(PointerRoutedEventArgs e, PointerChange change)
    {
        if (sender is null) return;
        var point = e.GetCurrentPoint(picture);
        bool inside = InputView.Map(point.Position.X, point.Position.Y, pointer.Captured.HasValue, out int x, out int y);
        bool foreground = keyboard?.IsForeground == true;
        var next = PressedButtons(point.Properties);
        uint id = e.Pointer.PointerId;
        var action = pointer.Route(change, id, next, inside, foreground, InControl);
        if (action == PointerAction.Focus)
        {
            // A click that takes control back, even on the letterbox, only focuses the view.
            // The Mac pointer joins the local one so the next click lands where it is aimed.
            released = false;
            Focus(FocusState.Pointer);
            UpdateFocus();
            bool remote = inside && keyboard?.IsForeground == true && InControl;
            if (remote) sender.Queue.Add(InputMessage.Pointer(x, y, 0, move: true));
            ShowRemoteCursor(remote);
            e.Handled = true;
            return;
        }
        ShowRemoteCursor(inside && foreground && InControl);
        if (action == PointerAction.Cancel)
        {
            ReleasePointer();
            return;
        }
        if (action == PointerAction.Ignore) return;
        DrainKeys();
        if (!InControl) return; // A queued local shortcut may have released control.
        if (action == PointerAction.Capture && !picture.CapturePointer(e.Pointer)) return;
        keys.FlushModifiers(SendKey);
        bool endCapture = pointer.Captured.HasValue && next == 0;
        sender.Queue.Add(pointer.Forward(id, x, y, next));
        if (endCapture) picture.ReleasePointerCaptures();
        e.Handled = true;
    }

    private void WheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (this.sender is null) return;
        long observed = perfLog is null ? 0 : Stopwatch.GetTimestamp();
        bool inControl = InControl;
        if (!inControl && perfLog is null) return;
        var point = e.GetCurrentPoint(picture);
        var p = point.Properties;
        // Use the device identity reported by WinUI: a high-resolution mouse may also emit fractional deltas.
        bool touchpad = e.Pointer.PointerDeviceType == PointerDeviceType.Touchpad;
        var gesture = perfLog?.Counters.Wheel(touchpad, p.IsHorizontalMouseWheel, p.MouseWheelDelta, observed);
        if (!inControl) return;
        if (!InputView.Map(point.Position.X, point.Position.Y, pointer.Captured.HasValue, out int x, out int y)) return;
        DrainKeys();
        if (pointer.WheelButtons(InControl, keyboard?.IsForeground == true, PressedButtons(p)) is not { } held) return;
        int units = p.IsHorizontalMouseWheel ? WindowKeyboard.WheelScrollChars : WindowKeyboard.WheelScrollLines;
        if (wheel.Add(p.MouseWheelDelta, units, p.IsHorizontalMouseWheel, touchpad) is { } scroll)
        {
            keys.FlushModifiers(SendKey);
            this.sender.Queue.Add(InputMessage.Wheel(x, y, held, scroll, gesture, pointer.RefreshDragPosition));
        }
        e.Handled = true;
    }
}
