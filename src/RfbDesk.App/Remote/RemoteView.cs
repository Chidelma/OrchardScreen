using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using RfbDesk.Protocol;
using WinRT;

namespace RfbDesk.App.Remote;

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
    private readonly KeyboardState keys = new();
    private readonly Queue<(int Code, bool Down)> rawKeys = new();
    private bool drainScheduled;
    private RenderLoop? renderer;
    private InputSender? sender;
    private WindowKeyboard? keyboard;
    private RfbSession? session;
    private Action<DisplayLayout>? layoutHandler;
    private Action<CursorShape>? cursorHandler;
    private ScaleMode scale;
    private ModifierLayout modifiers;
    private bool systemKeys, updatingBars, released;
    private int frameWidth, frameHeight;
    private Viewport view;
    private PointerButtons buttons;
    private uint? captured;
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

    public void Attach(RfbSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Detach();
        this.session = session;
        released = false;
        (frameWidth, frameHeight) = (session.Framebuffer.Width, session.Framebuffer.Height);
        var ui = DispatcherQueue;
        var loop = new RenderLoop(session, () => ui.TryEnqueue(() => renderer?.BindOnUI(SetSwapChain)),
            ex => ui.TryEnqueue(() =>
            {
                if (this.session != session) return;
                renderError.Text = ex.Message;
                renderError.Visibility = Visibility.Visible;
            }));
        renderer = loop;
        sender = new InputSender(session);
        layoutHandler = layout => ui.TryEnqueue(() =>
        {
            if (renderer != loop) return;
            (frameWidth, frameHeight) = (layout.Width, layout.Height);
            UpdateView();
        });
        cursorHandler = shape => ui.TryEnqueue(() =>
        {
            if (renderer == loop) picture.SetCursor(cursors.Get(shape));
        });
        session.LayoutChanged += layoutHandler;
        session.CursorChanged += cursorHandler;
        SetupKeyboard();
        UpdateView();
    }

    public void Detach()
    {
        if (session is null) return;
        session.LayoutChanged -= layoutHandler;
        session.CursorChanged -= cursorHandler;
        layoutHandler = null;
        cursorHandler = null;
        keyboard?.Dispose();
        keyboard = null;
        Blur();
        session = null;
        sender!.Dispose();
        sender = null;
        var old = renderer;
        renderer = null;
        SetSwapChain(0);
        old!.Dispose();
        renderError.Visibility = Visibility.Collapsed;
        picture.SetCursor(null);
        cursors.Dispose();
        frameWidth = frameHeight = 0;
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

    private void UpdateView()
    {
        if (updatingBars) return;
        updatingBars = true;
        try
        {
            var size = SurfaceSize.FromDips(panel.ActualWidth, panel.ActualHeight,
                panel.CompositionScaleX, panel.CompositionScaleY);
            ConfigureBar(horizontal, frameWidth, size.Width);
            ConfigureBar(vertical, frameHeight, size.Height);
            view = Viewport.Create(size, frameWidth, frameHeight, scale, horizontal.Value, vertical.Value);
            renderer?.SetSurface(size, scale, horizontal.Value, vertical.Value);
        }
        finally { updatingBars = false; }
    }

    private void ConfigureBar(ScrollBar bar, int frame, int surface)
    {
        bar.Maximum = scale == ScaleMode.Actual ? Math.Max(0, frame - surface) : 0;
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
        }) { CaptureSystemKeys = systemKeys };
        UpdateFocus();
    }

    private void UpdateFocus()
    {
        bool focused = XamlRoot is not null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), this);
        keyboard?.Focus(focused && !released);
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
                if (action == global::RfbDesk.App.Remote.LocalCommand.ReleaseInput)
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

    private void PointerChanged(object sender, PointerRoutedEventArgs e)
    {
        if (this.sender is null || (captured.HasValue && captured != e.Pointer.PointerId)) return;
        var point = e.GetCurrentPoint(picture);
        if (!view.Map(point.Position.X, point.Position.Y, captured.HasValue, out int x, out int y)) return;
        DrainKeys();
        keys.FlushModifiers(SendKey);
        var p = point.Properties;
        var next = (p.IsLeftButtonPressed ? PointerButtons.Left : 0) |
            (p.IsRightButtonPressed ? PointerButtons.Right : 0) | (p.IsMiddleButtonPressed ? PointerButtons.Middle : 0);
        if (released && next == 0) return;
        bool transition = next != buttons;
        if (transition && buttons == 0)
        {
            if (p.PointerUpdateKind is not (PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.RightButtonPressed
                or PointerUpdateKind.MiddleButtonPressed)) return;
            released = false;
            Focus(FocusState.Pointer);
            UpdateFocus();
            if (!picture.CapturePointer(e.Pointer)) return;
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
        if (this.sender is null || released) return;
        var point = e.GetCurrentPoint(picture);
        if (!view.Map(point.Position.X, point.Position.Y, captured.HasValue, out int x, out int y)) return;
        DrainKeys();
        keys.FlushModifiers(SendKey);
        var p = point.Properties;
        int steps = p.IsHorizontalMouseWheel ? wheelX.Add(p.MouseWheelDelta) : wheelY.Add(p.MouseWheelDelta);
        this.sender.Queue.Wheel(x, y, buttons, p.IsHorizontalMouseWheel, steps);
        e.Handled = true;
    }
}
