using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Diagnostics;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Desktop.Resources;
using OrchardScreen.Windows.Input;
using OrchardScreen.Windows.Rendering;
using WinRT;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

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
    private global::Windows.UI.ViewManagement.UISettings? uiSettings;
    private readonly KeyboardState keys = new(WindowKeyboard.Character);
    private readonly DispatcherQueueTimer modifierTimer;
    private readonly Queue<(int Code, bool Down)> rawKeys = new();
    private bool drainScheduled;
    private RenderLoop? renderer;
    private MetricsRecorder? metrics;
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
    private DropDrag? drop;
    private FileTransfers? transfers;
    private int dragGeneration;

    public event EventHandler<LocalCommand>? LocalCommand;
    internal event Action? ViewportChanged;
    /// <summary>Raised on the UI thread. Null when no copy is running.</summary>
    internal event Action<FileTransferState?>? TransferChanged;
    internal event Action<FileTransferResult>? TransferCompleted;
    /// <summary>The Mac doesn't accept files dropped from this PC.</summary>
    internal event Action? DropRefused;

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
        cursorLayer.Children.Add(cursorImage);
        picture.Children.Add(cursorLayer);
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
        picture.PointerCaptureLost += (_, e) => { if (desktopContact == e.Pointer.PointerId) ReleaseDesktopButtons(); else if (pointer.Captured == e.Pointer.PointerId) ReleasePointer(); };
        picture.PointerCanceled += (_, e) => { if (desktopContact == e.Pointer.PointerId) ReleaseDesktopButtons(); else if (pointer.Captured == e.Pointer.PointerId) ReleasePointer(); };
        picture.AllowDrop = true;
        picture.DragEnter += OnDragEnter;
        picture.DragOver += OnDragOver;
        picture.DragLeave += (_, _) => { dragGeneration++; drop?.Leave(); };
        picture.Drop += OnDrop;
    }

    internal void Attach(RfbSession session, MetricsRecorder? metrics)
    {
        ArgumentNullException.ThrowIfNull(session);
        Detach();
        this.session = session;
        try
        {
            this.metrics = metrics;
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
        released = false;
        var ui = DispatcherQueue;
        var loop = new RenderLoop(session, metrics, () => ui.TryEnqueue(() => renderer?.BindOnUI(SetSwapChain)),
            () => ui.TryEnqueue(UpdateView),
            ex => ui.TryEnqueue(() =>
            {
                if (this.session != session) return;
                StopDesktopPointer();
                renderError.Text = ex.Message;
                renderError.Visibility = Visibility.Visible;
            }));
        renderer = loop;
        var copies = new FileTransfers(session);
        sender = new InputSender(session, () => loop.InputView.Region, copies);
        transfers = copies;
        copies.StateChanged += state => ui.TryEnqueue(() => { if (transfers == copies) TransferChanged?.Invoke(state); });
        copies.Completed += result => ui.TryEnqueue(() => { if (transfers == copies) TransferCompleted?.Invoke(result); });
        drop = new DropDrag(session, sender.Queue, copies);
        cursorHandler = shape => ui.TryEnqueue(() =>
        {
            if (renderer != loop) return;
            try
            {
                if (!ReferenceEquals(cursorShape, shape))
                {
                    cursorShape = shape;
                    if (DesktopPointerActive) SetOverlayShape();
                }
                remoteCursor = cursors.Get(shape);
                if (showingRemote && !DesktopPointerActive) picture.SetCursor(remoteCursor);
            }
            catch (Exception error) when (relativeMouse != null) { StopDesktopPointer(error.Message); }
        });
        session.CursorChanged += cursorHandler;
        SetupKeyboard();
        UpdateView();
    }

    // An earlier detach, such as on Unloaded, owns the drain that a later close waits for.
    private Task inputWritten = Task.CompletedTask;

    /// <summary>The task completes once the input queued before detaching is written.</summary>
    public Task Detach()
    {
        if (session is not { } previous) return inputWritten;
        StopDesktopPointer();
        cursorShape = null;
        cursorImage.Source = null;
        session = null;

        // Dispose every resource acquired so far, including when unbinding the panel fails.
        using var oldCursors = cursors;
        metrics = null;
        using var oldRenderer = renderer;
        renderer = null;
        var oldSender = sender;
        try
        {
            // The drag's cancel and button release must reach the sender before it closes.
            drop?.Detach();
            drop = null;
            transfers?.Detach();
            transfers = null;
            TransferChanged?.Invoke(null);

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
        finally { inputWritten = oldSender?.Close() ?? Task.CompletedTask; }
        return inputWritten;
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

    internal Task<CapturedPicture?> CapturePictureAsync(CancellationToken timeout) =>
        renderer?.CapturePictureAsync(timeout) ?? Task.FromResult<CapturedPicture?>(null);

    /// <summary>Match window is changing the Mac's resolution: the picture morphs into the new one when it arrives,
    /// unless Windows' animation effects are off.</summary>
    internal void ExpectResize() => renderer?.ExpectResize(animate: AnimationsEnabled());

    private bool AnimationsEnabled()
    {
        try { return (uiSettings ??= new()).AnimationsEnabled; }
        catch (Exception error) when (error is COMException or InvalidCastException) { return true; }
    }

    private Viewport PresentedView => renderer?.PresentedView ?? default;

    private Viewport InputView => renderer?.InputView ?? default;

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
            UpdatePointerClip();
        }
        catch (Exception error) when (relativeMouse != null) { StopDesktopPointer(error.Message); }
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
        }, Blur) { CaptureSystemKeys = systemKeys, MouseInput = SampleDesktopPointer };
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
            var command = keys.Change(k.Code, k.Down, modifiers, SendKey, pointer.Buttons != 0 || desktopPointer.Buttons != 0);
            if (command is { } action)
            {
                if (action == global::OrchardScreen.Desktop.Input.LocalCommand.ReleaseInput)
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

    internal Func<CancellationToken, Task>? BeforePaste { get; set; }

    private void SendKey(uint symbol, bool down) => sender?.Queue.Add(InputMessage.Key(symbol, down,
        keys.IsPaste(symbol, down) ? BeforePaste : null));

    private void Blur()
    {
        DrainKeys();
        ClearInput();
    }

    private void ClearInput()
    {
        StopDesktopPointer();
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
        try { RoutePointer(e, change); }
        catch (Exception error) when (relativeMouse != null) { StopDesktopPointer(error.Message); }
    }

    private void RoutePointer(PointerRoutedEventArgs e, PointerChange change)
    {
        if (sender is null) return;
        var point = e.GetCurrentPoint(picture);
        if (DesktopPointerActive)
        {
            if (desktopContact == e.Pointer.PointerId || change == PointerChange.Pressed && desktopContact is null)
            {
                DrainKeys();
                if (!DesktopPointerActive) return;
                var buttons = PressedButtons(point.Properties);
                // With no picture taking input, e.g. during a resize transition, a held button still releases
                // but nothing new is pressed, as with the local pointer.
                if (InputView.Scale <= 0) buttons &= desktopPointer.Buttons;
                if (buttons != desktopPointer.Buttons &&
                    (desktopContact.HasValue || change == PointerChange.Pressed && picture.CapturePointer(e.Pointer)))
                {
                    keys.FlushModifiers(SendKey);
                    sender.Queue.Add(desktopPointer.SetButtons(buttons));
                    desktopContact = buttons == 0 ? null : e.Pointer.PointerId;
                    if (buttons == 0) picture.ReleasePointerCaptures();
                }
            }
            e.Handled = true;
            return;
        }
        if (change == PointerChange.Moved && lastWarp is { } warp && warp.Matches(point.Position.X, point.Position.Y)) return;
        lastWarp = null;
        var view = InputView;
        bool inside = view.Map(point.Position.X, point.Position.Y, pointer.Captured.HasValue, out int x, out int y);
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
            if (remote) sender.Queue.Add(InputMessage.Pointer(x, y, 0, move: true) with { Region = view.Region });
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
        sender.Queue.Add(pointer.Forward(id, x, y, next, view.Region));
        if (endCapture) picture.ReleasePointerCaptures();
        e.Handled = true;
    }

    private void WheelChanged(object sender, PointerRoutedEventArgs e)
    {
        try { RouteWheel(e); }
        catch (Exception error) when (relativeMouse != null) { StopDesktopPointer(error.Message); }
    }

    private void RouteWheel(PointerRoutedEventArgs e)
    {
        if (this.sender is null || !InControl) return;
        var point = e.GetCurrentPoint(picture);
        var p = point.Properties;
        // Use the device identity reported by WinUI: a high-resolution mouse may also emit fractional deltas.
        bool touchpad = e.Pointer.PointerDeviceType == PointerDeviceType.Touchpad;
        DrainKeys();
        if (!InControl) return;
        WheelDelta? step = null;
        var view = InputView;
        int x = 0, y = 0;
        var buttons = DesktopPointerActive ? desktopPointer.Buttons :
            pointer.WheelButtons(true, keyboard?.IsForeground == true, PressedButtons(p));
        if (buttons is { } held && (DesktopPointerActive ? view.Scale > 0 : view.Map(point.Position.X, point.Position.Y, pointer.Captured.HasValue, out x, out y)))
        {
            int units = p.IsHorizontalMouseWheel ? WindowKeyboard.WheelScrollChars : WindowKeyboard.WheelScrollLines;
            step = wheel.Add(p.MouseWheelDelta, units, p.IsHorizontalMouseWheel, touchpad);
            if (step is { } scroll)
            {
                keys.FlushModifiers(SendKey);
                this.sender.Queue.Add(InputMessage.Wheel(x, y, held, scroll,
                    DesktopPointerActive ? desktopPointer.DragMoved : pointer.RefreshDragPosition) with
                    { Region = view.Region, Global = DesktopPointerActive ? desktopPointer.Position : null });
            }
            e.Handled = true;
        }
        if (touchpad || e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            metrics?.RecordWheel(touchpad, p.IsHorizontalMouseWheel, p.MouseWheelDelta, step.HasValue);
    }

    internal void CancelTransfers() => transfers?.Cancel();

    // Files dragged in from Explorer. The window is usually in the background, so this path
    // doesn't depend on keyboard focus or pointer capture.
    private async void OnDragEnter(object sender, DragEventArgs e)
    {
        int generation = ++dragGeneration;
        if (DesktopPointerActive || drop is null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        if (session?.CanReceiveFiles != true)
        {
            DropRefused?.Invoke();
            return;
        }
        var target = drop;
        var deferral = e.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items;
            // The source app provides the items; it may have exited or refused.
            try { items = await e.DataView.GetStorageItemsAsync(); }
            catch (Exception) { return; }
            // A newer drag, or a detach and reattach, happened while the source was answering.
            if (generation != dragGeneration || target != drop) return;
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
            UploadSource[] selected;
            try { selected = await Task.Run(() => UploadSources.Select(paths)); }
            catch (Exception error) when (UploadSources.IsSourceError(error)) { selected = []; }
            if (generation != dragGeneration || target != drop || !target.Enter(selected)) return;
            var p = e.GetPosition(picture);
            var view = InputView;
            bool inside = view.Map(p.X, p.Y, false, out int x, out int y);
            Accept(e, inside);
            target.Over(inside, x, y, view.Region);
        }
        finally { deferral.Complete(); }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (DesktopPointerActive || drop is null) return;
        var p = e.GetPosition(picture);
        var view = InputView;
        bool inside = view.Map(p.X, p.Y, false, out int x, out int y);
        if (drop.Accepting) Accept(e, inside);
        drop.Over(inside, x, y, view.Region);
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        dragGeneration++;
        if (DesktopPointerActive || drop is null) return;
        var p = e.GetPosition(picture);
        var view = InputView;
        bool inside = view.Map(p.X, p.Y, false, out int x, out int y);
        drop.Drop(inside, x, y, view.Region);
    }

    private static void Accept(DragEventArgs e, bool inside = true)
    {
        e.AcceptedOperation = inside ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.Caption = inside ? Strings.TransferCopyToMac : "";
        e.DragUIOverride.IsCaptionVisible = inside;
    }
}
