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
using RfbDesk.Client;
using RfbDesk.Viewer.Diagnostics;
using RfbDesk.Viewer.Input;
using RfbDesk.Viewer.Rendering;
using RfbDesk.Windows.Input;
using RfbDesk.Windows.Rendering;
using WinRT;

namespace RfbDesk.Windows;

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
    private DispatcherQueueTimer? modifierTimer;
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
    private PointerButtons buttons;
    private uint? captured;
    private InputCursor? remoteCursor;
    private bool showingRemote;
    private int pendingSeen;
    private int lastX, lastY;
    private WheelAccumulator wheelX, wheelY;

    public event EventHandler<LocalCommand>? LocalCommand;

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
        panel.CompositionScaleChanged += (_, _) => UpdateView();
        Loaded += (_, _) => { SetupKeyboard(); UpdateView(); };
        Unloaded += (_, _) => Detach();
        GotFocus += (_, _) => UpdateFocus();
        LostFocus += (_, _) => UpdateFocus();
        picture.PointerPressed += PointerChanged;
        picture.PointerMoved += PointerChanged;
        picture.PointerReleased += PointerChanged;
        picture.PointerWheelChanged += WheelChanged;
        picture.PointerCaptureLost += (_, e) => { if (captured == e.Pointer.PointerId) ReleasePointer(); };
        picture.PointerCanceled += (_, e) => { if (captured == e.Pointer.PointerId) ReleasePointer(); };
    }

    public void Attach(RfbSession session) => Attach(session, () => null, () => null);

    internal void Attach(RfbSession session, Func<PerfLog?> createLog, Func<SessionMetrics?> createMetrics)
    {
        ArgumentNullException.ThrowIfNull(session);
        Detach();
        this.session = session;
        try
        {
            perfLog = createLog();
            metrics = createMetrics();
            AttachScreen(session);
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
        }, () => { DrainKeys(); keys.Blur(SendKey); rawKeys.Clear(); }) { CaptureSystemKeys = systemKeys };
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
            var command = keys.Change(k.Code, k.Down, modifiers, SendKey, buttons != 0);
            if (command is { } action)
            {
                if (action == global::RfbDesk.Viewer.Input.LocalCommand.ReleaseInput)
                {
                    released = true;
                    keyboard?.Focus(false);
                    ReleasePointer();
                    keys.Blur(SendKey);
                    rawKeys.Clear();
                    wheelX = wheelY = default;
                }
                var owner = sender;
                DispatcherQueue.TryEnqueue(() => { if (owner == sender) LocalCommand?.Invoke(this, action); });
            }
        }
        // A modifier held on its own (Option over a menu, Command while hovering) reaches the
        // Mac once it is clearly not the start of a local shortcut. Each new modifier restarts the wait.
        int pending = keys.PendingModifiers;
        if (pending == 0) modifierTimer?.Stop();
        else if (pending != pendingSeen)
        {
            if (modifierTimer is null)
            {
                modifierTimer = DispatcherQueue.CreateTimer();
                modifierTimer.Interval = TimeSpan.FromMilliseconds(250);
                modifierTimer.IsRepeating = false;
                modifierTimer.Tick += (_, _) => keys.FlushModifiers(SendKey);
            }
            modifierTimer.Stop();
            modifierTimer.Start();
        }
        pendingSeen = pending;
    }

    private void SendKey(uint symbol, bool down) => sender?.Queue.Add(InputMessage.Key(symbol, down));

    private void Blur()
    {
        DrainKeys();
        keys.Blur(SendKey);
        ReleasePointer();
        wheelX = wheelY = default;
    }

    private void ReleasePointer()
    {
        if (buttons != 0) sender?.Queue.Add(InputMessage.Pointer(lastX, lastY, 0));
        buttons = 0;
        if (captured is null) return;
        captured = null;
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

    private void PointerChanged(object sender, PointerRoutedEventArgs e)
    {
        if (this.sender is null || (captured.HasValue && captured != e.Pointer.PointerId)) return;
        var point = e.GetCurrentPoint(picture);
        bool inside = InputView.Map(point.Position.X, point.Position.Y, captured.HasValue, out int x, out int y);
        bool foreground = keyboard?.IsForeground == true;
        var p = point.Properties;
        var next = (p.IsLeftButtonPressed ? PointerButtons.Left : 0) |
            (p.IsRightButtonPressed ? PointerButtons.Right : 0) | (p.IsMiddleButtonPressed ? PointerButtons.Middle : 0);
        bool pressed = next != 0 && buttons == 0 && p.PointerUpdateKind is PointerUpdateKind.LeftButtonPressed or
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.MiddleButtonPressed;
        if (pressed && !InControl)
        {
            // A click that takes control back, even on the letterbox, only focuses the view.
            // The Mac pointer joins the local one so the next click lands where it is aimed.
            released = false;
            Focus(FocusState.Pointer);
            UpdateFocus();
            if (inside)
            {
                (lastX, lastY) = (x, y);
                this.sender.Queue.Add(InputMessage.Pointer(x, y, 0, move: true));
            }
            ShowRemoteCursor(inside && foreground);
            e.Handled = true;
            return;
        }
        // The letterbox, a released keyboard and a background window show the Windows arrow.
        ShowRemoteCursor(inside && foreground && InControl);
        if (!inside)
        {
            if (captured.HasValue && next == 0) ReleasePointer();
            return;
        }
        // Without control, or passing over a background window, the Mac pointer stays put.
        if (next == 0 && buttons == 0 && (!foreground || !InControl)) return;
        DrainKeys();
        keys.FlushModifiers(SendKey);
        bool transition = next != buttons;
        if (transition && buttons == 0)
        {
            if (!pressed || !picture.CapturePointer(e.Pointer)) return;
            captured = e.Pointer.PointerId;
        }
        buttons = next;
        (lastX, lastY) = (x, y);
        this.sender.Queue.Add(InputMessage.Pointer(x, y, next, !transition));
        if (next == 0) ReleasePointer();
        e.Handled = true;
    }

    private void WheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (this.sender is null) return;
        long observed = perfLog is null ? 0 : Stopwatch.GetTimestamp();
        bool inControl = InControl;
        if (!inControl && perfLog is null) return;
        var point = e.GetCurrentPoint(picture);
        // Use the device identity reported by WinUI: a high-resolution mouse may also emit fractional deltas.
        var gesture = perfLog?.Counters.Wheel(e.Pointer.PointerDeviceType == PointerDeviceType.Touchpad,
            point.Properties.MouseWheelDelta, observed);
        if (!inControl) return;
        if (!InputView.Map(point.Position.X, point.Position.Y, captured.HasValue, out int x, out int y)) return;
        DrainKeys();
        keys.FlushModifiers(SendKey);
        var p = point.Properties;
        int lines = p.IsHorizontalMouseWheel ? WindowKeyboard.WheelScrollChars : WindowKeyboard.WheelScrollLines;
        int steps = p.IsHorizontalMouseWheel ? wheelX.Add(p.MouseWheelDelta, lines) : wheelY.Add(p.MouseWheelDelta, lines);
        this.sender.Queue.Wheel(x, y, buttons, p.IsHorizontalMouseWheel, steps, gesture);
        e.Handled = true;
    }
}
