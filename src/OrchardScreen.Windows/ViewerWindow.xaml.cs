using System.Security.Authentication;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Viewer.Sessions;
using OrchardScreen.Windows.Audio;
using OrchardScreen.Windows.Clipboard;
using OrchardScreen.Windows.Rendering;

namespace OrchardScreen.Windows;

// Before connecting, choose the viewer's initial client area on the launcher's monitor.
// The handshake and the new window use the same physical viewport.
internal readonly record struct ViewerPlacement(int X, int Y, int Width, int Height, double Dpi)
{
    internal int ViewHeight => Math.Max(1, Height - (int)Math.Ceiling(32 * Dpi));
    internal DesktopSize? Desktop => DesktopSize.Match(Width / Dpi, ViewHeight / Dpi, Dpi, Dpi);

    internal static ViewerPlacement ForWindow(Window owner)
    {
        var area = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double dpi = NativeWindow.Scale(owner);
        int width = (int)(area.Width * 0.9), height = (int)(area.Height * 0.9);
        return new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2,
            width, height, dpi);
    }
}

/// <summary>One Mac. The window holds only the remote screen; commands live in the title bar menu,
/// or in full screen in a bar that appears when the pointer rests at the top centre.</summary>
public sealed partial class ViewerWindow : Window
{
    private readonly SavedHost host;
    private readonly DispatcherQueueTimer revealTimer, hideTimer, noticeTimer, resizeTimer, transferTimer;
    private readonly ClipboardSync clipboard;
    private readonly ViewerConnection connection;
    private WindowResolution resolution;
    private RfbSession? displaySession;
    private bool closed, startPointerOnMenuClose;
    private Action? detachDisplayEvents;
    private bool signInNeeded, keyboardReleased, active, placingWindow;

    private const string PointerNotice = "The pointer moves across all Mac displays. Press Ctrl+Alt+Shift+P to release it.";

    internal SavedHost Host => host;

    internal ViewerWindow(RfbSession session, SavedHost host, Settings settings, DesktopSize desktop, ViewerPlacement? placement)
    {
        connection = new(session);
        resolution = new(desktop);
        this.host = host;
        InitializeComponent();
        NativeWindow.SetAppIcon(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(ViewerTitleBar);
        Title = ViewerTitleBar.Title = FullScreenTitle.Text = host.DisplayName;
        ViewerTitleBar.Subtitle = host.Login;
        MatchItem.IsChecked = settings.Resolution == DesktopResolution.MatchWindow;
        if (placement is { } initial)
        {
            placingWindow = true;
            AppWindow.MoveAndResize(new(initial.X, initial.Y, initial.Width, initial.Height));
            void FirstLayout(object sender, RoutedEventArgs args)
            {
                Remote.Loaded -= FirstLayout;
                var outer = AppWindow.Size;
                var viewport = Remote.WindowViewport;
                if (viewport.Width > 0 && viewport.Height > 0)
                {
                    // Extended title bars change the usable area. Measure it before matching the Mac.
                    var next = viewport.WindowForViewport(outer.Width, outer.Height, initial.Width, initial.ViewHeight);
                    if (next != (outer.Width, outer.Height)) AppWindow.Resize(new(next.Width, next.Height));
                }
                placingWindow = false;
                ScheduleResize();
            }
            Remote.Loaded += FirstLayout;
        }
        else FitToMac(desktop.RenderWidth, desktop.RenderHeight);

        revealTimer = Timer(400, () => FullScreenBar.Visibility = Visibility.Visible);
        hideTimer = Timer(250, () =>
        {
            if (SessionMenu.IsOpen) return;
            FullScreenBar.Visibility = Visibility.Collapsed;
            BarHint.Visibility = Visibility.Collapsed;
        });
        noticeTimer = Timer(2500, () => Notice.Visibility = Visibility.Collapsed);
        resizeTimer = Timer(275, () =>
        {
            resolution.Desired = WindowDesktop();
            SendResize();
        });
        AppWindow.Changed += OnAppWindowChanged;
        Remote.ViewportChanged += ScheduleResize;
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);

        Remote.ScaleMode = settings.Scale;
        Remote.Modifiers = settings.Modifiers;
        ActualItem.IsChecked = settings.Scale == ScaleMode.Actual;
        FitItem.IsChecked = !ActualItem.IsChecked;
        LabelsItem.IsChecked = settings.Modifiers == ModifierLayout.Labels;
        PositionalItem.IsChecked = !LabelsItem.IsChecked;

        var noticeQueue = DispatcherQueue;
        clipboard = new(settings.SyncClipboard, text => noticeQueue.TryEnqueue(() =>
        {
            if (!closed) ShowNotice(text, seconds: 4);
        }), value =>
        {
            ClipboardItem.IsChecked = value;
            SettingsStore.Save(SettingsStore.Load() with { SyncClipboard = value });
        });
        ClipboardItem.IsChecked = settings.SyncClipboard;
        Activated += (_, e) =>
        {
            active = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!active) Remote.StopDesktopPointer();
            if (active)
            {
                clipboard.Activated();
                // A notice raised while the window was in the background starts counting now.
                if (Notice.Visibility == Visibility.Visible && !noticeTimer.IsRunning) noticeTimer.Start();
            }
        };

        Remote.DesktopPointerStopped += PointerStopped;
        Remote.LocalCommand += OnLocalCommand;
        // A copy that finishes within the delay never shows the card.
        transferTimer = Timer(350, () => TransferCard.Visibility = Visibility.Visible);
        Remote.TransferChanged += ShowTransfer;
        Remote.TransferCompleted += result => { if (DescribeTransfer(result) is { } text) ShowNotice(text, seconds: 5); };
        Remote.DropRefused += () => ShowNotice("This Mac doesn't accept files copied from another computer.", seconds: 4);
        Remote.GotFocus += (_, _) => SetKeyboardReleased(false);
        Closed += async (_, _) =>
        {
            Remote.StopDesktopPointer();
            closed = true;
            await StopAsync();
        };
    }

    private DispatcherQueueTimer Timer(int milliseconds, Action tick)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => tick();
        return timer;
    }

    /// <summary>Sizes the window so the Mac's screen fills it at 1:1, or at the largest scale
    /// that fits 90% of the work area, with no black bars.</summary>
    private void FitToMac(int width, int height)
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int titleBar = (int)Math.Ceiling(32 * NativeWindow.Scale(this));
        double scale = Math.Min(1, Math.Min(area.Width * 0.9 / width, (area.Height * 0.9 - titleBar) / height));
        AppWindow.ResizeClient(new((int)(width * scale), (int)(height * scale) + titleBar));
    }

    internal void Start(RfbSession session, Settings settings, DesktopSize desktop)
    {
        void Dispatch(Action update) => DispatcherQueue.TryEnqueue(() =>
        {
            if (connection.Current == session) update();
        });
        var scope = connection.Scope!;
        scope.Detach = () =>
        {
            DetachDisplay();
            clipboard.Detach();
            Remote.Detach();
        };
        // The final row is written after the session has ended, so its errors are not tied to the current session.
        scope.Metrics = settings.SaveMetrics ? new MetricsRecorder(session, SettingsStore.MetricsDirectory,
            error => DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed) ShowNotice($"Couldn't save connection metrics: {error}", seconds: 4);
            })) : null;
        Remote.Attach(session, scope.Metrics);
        MatchItem.Visibility = settings.AllowDisplayResize ? Visibility.Visible : Visibility.Collapsed;
        if (!settings.AllowDisplayResize) MatchItem.IsChecked = false;
        AttachDisplay(session, desktop, fitFirstLayout: !settings.AllowDisplayResize);
        scope.Audio = new SessionAudio(session, error => Dispatch(() => ShowNotice(error, seconds: 5)), scope.Metrics,
            (rate, channels, recordQueueDepth) => new WasapiPlayback(rate, channels, recordQueueDepth));
        clipboard.Attach(session);
        FocusRemote();
        scope.StartReader(async token =>
        {
            try
            {
                while (true) await session.ReadMessageAsync(token);
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) Dispatch(() => ShowEnded(Errors.DescribeEnded(error, host), signIn: false));
            }
        });
    }

    private DesktopSize? WindowDesktop() =>
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } ? null : Remote.WindowDesktop;

    private void ScheduleResize()
    {
        resizeTimer.Stop();
        resolution.Desired = null;
        if (!placingWindow && MatchItem.IsChecked && displaySession is not null) resizeTimer.Start();
    }

    private void AttachDisplay(RfbSession session, DesktopSize desktop, bool fitFirstLayout)
    {
        displaySession = session;
        resolution = new(desktop);
        void Confirm(DisplayLayout layout)
        {
            var region = session.SessionDisplay(layout);
            if (!session.DisplayRequestPending) resolution.Confirm(DesktopSize.From(region));
            PointerItem.Visibility = layout.HasMultipleDisplays ? Visibility.Visible : Visibility.Collapsed;
            if (!layout.HasMultipleDisplays) Remote.StopDesktopPointer("Pointer released: the Mac now has one display.");
            if (!fitFirstLayout) return;
            fitFirstLayout = false;
            // The first RFB layout can still describe the combined framebuffer while selection is in flight.
            var pixels = layout.Displays.FirstOrDefault(d => d.Id == region.DisplayId)?.ScaledBounds ?? region.Pixels;
            FitToMac(pixels.Width, pixels.Height);
        }
        if (session.Layout is { } initial) Confirm(initial);
        void Dispatch(Action action) => DispatcherQueue.TryEnqueue(() => { if (session == displaySession) action(); });
        void LayoutChanged(DisplayLayout layout) => Dispatch(() =>
        {
            Confirm(layout);
            SendResize();
        });
        MediaSession? observed = null;
        void Settled() => Dispatch(SendResize);
        // Media decides which display this session owns. Its answer can arrive before the UI subscribes.
        void Reconfirm()
        {
            if (!session.DisplayRequestPending && session.Layout is { } current) Confirm(current);
            SendResize();
        }
        void StateChanged(MediaState state) => Dispatch(() =>
        {
            if (state == MediaState.Failed) Remote.StopDesktopPointer("Pointer released: HEVC video stopped.");
            Reconfirm();
        });
        void MediaStarted(MediaSession media) => Dispatch(() =>
        {
            if (session.Media != media || ReferenceEquals(observed, media)) return;
            if (observed is not null) observed.StateChanged -= StateChanged;
            observed = media;
            media.StateChanged += StateChanged;
            Reconfirm();
        });
        session.LayoutChanged += LayoutChanged;
        session.MediaStarted += MediaStarted;
        session.MediaOrDisplaySettled += Settled;
        if (session.Media is { } media) MediaStarted(media);
        detachDisplayEvents = () =>
        {
            session.LayoutChanged -= LayoutChanged;
            session.MediaStarted -= MediaStarted;
            session.MediaOrDisplaySettled -= Settled;
            if (observed is not null) observed.StateChanged -= StateChanged;
        };
        ScheduleResize();
    }

    private void DetachDisplay()
    {
        resizeTimer.Stop();
        if (displaySession?.Layout is { } last) resolution.Confirm(DesktopSize.From(displaySession.SessionDisplay(last)));
        PointerItem.Visibility = Visibility.Collapsed;
        displaySession = null;
        detachDisplayEvents?.Invoke();
        detachDisplayEvents = null;
    }

    private async void SendResize()
    {
        if (!MatchItem.IsChecked || displaySession is not { } session) return;
        if (resolution.TakeRequest(session.IsMediaBusy || session.DisplayRequestPending) is not { } size) return;
        try
        {
            await session.SetDisplaySizeAsync(size.RenderWidth, size.RenderHeight,
                size.LogicalWidth, size.LogicalHeight, connection.Stopping);
        }
        catch (Exception error)
        {
            if (displaySession == session && !connection.Stopping.IsCancellationRequested)
                ShowEnded(Errors.DescribeEnded(error, host), signIn: false);
        }
    }

    private void OnMatchWindow(object sender, RoutedEventArgs e)
    {
        if (MatchItem.IsChecked) resolution.ResetRequest();
        ScheduleResize();
    }

    private async Task StopAsync()
    {
        try
        {
            await using var listener = clipboard;
            AppWindow.Changed -= OnAppWindowChanged;
            Remote.ViewportChanged -= ScheduleResize;
            revealTimer.Stop();
            hideTimer.Stop();
            noticeTimer.Stop();
            transferTimer.Stop();
            try { await clipboard.SettleAsync(); }
            finally { await connection.DisposeAsync(); }
        }
        finally { ((App)Application.Current).ViewerClosed(this); }
    }

    private void ShowEnded(string detail, bool signIn)
    {
        _ = connection.EndSession();
        // Full screen would hide the way back to Windows behind the overlay.
        if (IsFullScreen) ToggleFullScreen();
        signInNeeded = signIn || CredentialStore.Read(host) == null;
        EndedDetail.Text = detail;
        SetReconnecting(false);
        EndedOverlay.Visibility = Visibility.Visible;
        ReconnectButton.Focus(FocusState.Programmatic);
    }

    private void SetReconnecting(bool reconnecting)
    {
        EndedTitle.Text = reconnecting ? $"Reconnecting to {host.DisplayName}…" : "Disconnected";
        EndedDetail.Visibility = reconnecting ? Visibility.Collapsed : Visibility.Visible;
        ReconnectBusy.IsActive = reconnecting;
        ReconnectButton.Content = signInNeeded ? "Sign in…" : "Reconnect";
        ReconnectButton.IsEnabled = !reconnecting;
        CloseButton.Content = reconnecting ? "Cancel" : "Close";
        if (reconnecting) CloseButton.Focus(FocusState.Programmatic);
    }

    private async void OnReconnect(object sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || connection.Stopping.IsCancellationRequested) return;
        string? password = signInNeeded ? null : CredentialStore.Read(host);
        if (password == null)
        {
            ((App)Application.Current).ShowLauncher(host, focusPassword: true);
            Close();
            return;
        }
        SetReconnecting(true);
        try
        {
            var settings = SettingsStore.Load();
            bool match = MatchItem.IsChecked;
            var desktop = match ? WindowDesktop() ?? resolution.Current : resolution.Current;
            var next = new RfbSession(settings.CreateConnectionOptions(host, desktop));
            await connection.ReconnectAsync(next, ct => next.ConnectAsync(_ => ValueTask.FromResult<string?>(password), ct),
                session =>
                {
                    EndedOverlay.Visibility = Visibility.Collapsed;
                    Start(session, settings, desktop);
                });
        }
        catch (Exception error)
        {
            if (connection.Stopping.IsCancellationRequested) return;
            if (error is AuthenticationException) ShowEnded("Your saved password wasn't accepted. Sign in again to update it.", signIn: true);
            else ShowEnded(Errors.Describe(error, host), signIn: false);
        }
        finally
        {
            // Also after Cancel, which ends the attempt without an error.
            if (!connection.Stopping.IsCancellationRequested && EndedOverlay.Visibility == Visibility.Visible) SetReconnecting(false);
        }
    }

    /// <summary>Cancels a reconnect, or closes this Mac's window and returns to the launcher.</summary>
    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting) connection.CancelConnect();
        else OnDisconnect(sender, e);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        ((App)Application.Current).ShowLauncher();
        Close();
    }

    private void OnNewConnection(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowLauncher();

    private void OnLocalCommand(object? sender, LocalCommand command)
    {
        switch (command)
        {
            case LocalCommand.ToggleFullScreen: ToggleFullScreen(); break;
            case LocalCommand.ShowMenu: ShowMenu(); break;
            case LocalCommand.ToggleDesktopPointer: ToggleDesktopPointer(); break;
            case LocalCommand.ReleaseInput: ReleaseKeyboard(); break;
        }
    }

    // The same shortcuts when the screen doesn't have the keyboard; G then takes it back.
    private void OnShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        switch (sender.Key)
        {
            case global::Windows.System.VirtualKey.F: ToggleFullScreen(); break;
            case global::Windows.System.VirtualKey.M: ShowMenu(); break;
            case global::Windows.System.VirtualKey.P: ToggleDesktopPointer(); break;
            case global::Windows.System.VirtualKey.G: OnReleaseKeyboard(sender, new RoutedEventArgs()); break;
        }
    }

    private void OnDesktopPointer(object sender, RoutedEventArgs e)
    {
        // The flyout restores focus as it closes. Take keyboard and mouse ownership afterwards.
        if (SessionMenu.IsOpen) startPointerOnMenuClose = true;
        else ToggleDesktopPointer();
    }

    private void ToggleDesktopPointer()
    {
        if (Remote.DesktopPointerActive) { Remote.StopDesktopPointer(); return; }
        if (!Remote.ShowingVideo) { ShowNotice("Moving the pointer across displays needs HEVC video."); return; }
        if (displaySession?.Layout?.HasMultipleDisplays != true) { ShowNotice("The Mac has only one display."); return; }
        SetKeyboardReleased(false);
        FocusRemote();
        try
        {
            if (!Remote.StartDesktopPointer()) return;
            SetKeyboardReleased(false);
            ShowNotice(PointerNotice, 4);
        }
        catch (Exception error) when (Remote.DesktopPointerActive || error is System.ComponentModel.Win32Exception)
        {
            Remote.StopDesktopPointer();
            ShowNotice(error.Message);
        }
    }

    private void PointerStopped(string? reason)
    {
        SetKeyboardReleased(keyboardReleased);
        if (NoticeText.Text == PointerNotice) Notice.Visibility = Visibility.Collapsed;
        if (reason != null) ShowNotice(reason);
    }

    private void OnReleaseKeyboard(object sender, RoutedEventArgs e)
    {
        if (!keyboardReleased) ReleaseKeyboard();
        else
        {
            SetKeyboardReleased(false);
            FocusRemote();
        }
    }

    private void ReleaseKeyboard()
    {
        Remote.StopDesktopPointer();
        if (IsFullScreen) ToggleFullScreen();
        SetKeyboardReleased(true);
        MenuButton.Focus(FocusState.Programmatic);
        ShowNotice("Keyboard released. Click the screen or press Ctrl+Alt+Shift+G to resume.");
    }

    private void SetKeyboardReleased(bool value)
    {
        // Taking control back dismisses the "Keyboard released" notice.
        if (keyboardReleased && !value) Notice.Visibility = Visibility.Collapsed;
        keyboardReleased = value;
        ViewerTitleBar.Subtitle = Remote.DesktopPointerActive ? "Pointer across displays · Ctrl+Alt+Shift+P to release" : value ? "Keyboard released · Click the screen to resume" : host.Login;
        ReleaseItem.Text = value ? "Resume control" : "Release keyboard";
    }

    /// <summary>Typing goes to the Mac after opening, reconnecting and closing the menu.</summary>
    private void FocusRemote()
    {
        if (keyboardReleased || EndedOverlay.Visibility == Visibility.Visible) return;
        if (Remote.IsLoaded) Remote.Focus(FocusState.Programmatic);
        else
        {
            void OnRemoteLoaded(object s, RoutedEventArgs e) { Remote.Loaded -= OnRemoteLoaded; FocusRemote(); }
            Remote.Loaded += OnRemoteLoaded;
        }
    }

    private void ShowNotice(string text, double seconds = 2.5)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
        noticeTimer.Stop();
        noticeTimer.Interval = TimeSpan.FromSeconds(seconds);
        if (active) noticeTimer.Start();
    }

    private void OnShowMenu(object sender, RoutedEventArgs e) => ShowMenu();

    private void ShowMenu()
    {
        if (IsFullScreen)
        {
            FullScreenBar.Visibility = Visibility.Visible;
            SessionMenu.ShowAt(BarMenuButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Bottom });
        }
        else SessionMenu.ShowAt(MenuButton);
    }

    private void OnMenuOpened(object? sender, object e)
    {
        Remote.StopDesktopPointer();
        hideTimer.Stop();
    }
    private void OnMenuClosed(object? sender, object e)
    {
        // Disconnect closes the window from the menu; the menu then closes on a destroyed AppWindow.
        if (closed) return;
        hideTimer.Interval = TimeSpan.FromMilliseconds(250);
        if (IsFullScreen) hideTimer.Start();
        FocusRemote();
        if (startPointerOnMenuClose)
        {
            startPointerOnMenuClose = false;
            if (active) ToggleDesktopPointer();
        }
    }

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void OnToggleFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (IsFullScreen)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Default);
        }
        else
        {
            // Release the caption drag region while the windowed presenter still owns it.
            ExtendsContentIntoTitleBar = false;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        // ReleaseKeyboard can focus the title bar as soon as this call returns.
        UpdateFullScreenControls();
        FocusRemote();
    }

    private void OnAppWindowChanged(AppWindow window, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange) Remote.UpdatePointerClip();
        if (args.DidPresenterChange) UpdateFullScreenControls();
        if (args.DidSizeChange || args.DidPresenterChange) ScheduleResize();
    }

    private void UpdateFullScreenControls()
    {
        bool full = IsFullScreen;
        if (full == (ViewerTitleBar.Visibility == Visibility.Collapsed)) return;
        revealTimer.Stop();
        hideTimer.Stop();
        ViewerTitleBar.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        if (!full) ExtendsContentIntoTitleBar = true;
        FullScreenItem.Text = full ? "Exit full screen" : "Full screen";
        FullScreenIcon.Glyph = full ? "\uE73F" : "\uE740";
        Remote.CaptureSystemKeys = full;
        // Show the way out once, with its shortcut; afterwards the bar waits at the top centre.
        FullScreenBar.Visibility = BarHint.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        if (full) { hideTimer.Interval = TimeSpan.FromSeconds(3); hideTimer.Start(); }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsFullScreen || FullScreenBar.Visibility == Visibility.Visible) return;
        var point = e.GetCurrentPoint(Root);
        // A drag to the top edge belongs to the Mac (window tiling, menus).
        if (point.Properties is { IsLeftButtonPressed: true } or { IsRightButtonPressed: true } or { IsMiddleButtonPressed: true })
        {
            revealTimer.Stop();
            return;
        }
        var p = point.Position;
        bool atTopCentre = p.Y <= 2 && Math.Abs(p.X - Root.ActualWidth / 2) <= Root.ActualWidth * 0.15;
        if (!atTopCentre) revealTimer.Stop();
        else if (!revealTimer.IsRunning) revealTimer.Start();
    }

    private void OnBarEntered(object sender, PointerRoutedEventArgs e) => hideTimer.Stop();

    private void OnBarExited(object sender, PointerRoutedEventArgs e)
    {
        hideTimer.Interval = TimeSpan.FromMilliseconds(250);
        hideTimer.Start();
    }

    private void OnScale(object sender, RoutedEventArgs e)
    {
        Remote.ScaleMode = ActualItem.IsChecked ? ScaleMode.Actual : ScaleMode.Fit;
        SettingsStore.Save(SettingsStore.Load() with { Scale = Remote.ScaleMode });
    }

    private async void OnSyncClipboard(object sender, RoutedEventArgs e)
    {
        bool enabled = ClipboardItem.IsChecked;
        if (enabled) ClipboardItem.IsChecked = false; // The preference callback checks it after selector=1 succeeds.
        ClipboardItem.IsEnabled = false;
        try { await clipboard.SetEnabledAsync(enabled); }
        catch (Exception error) { if (!closed) ShowNotice(error.Message, seconds: 4); }
        finally { ClipboardItem.IsEnabled = true; }
    }

    private void OnKeys(object sender, RoutedEventArgs e)
    {
        Remote.Modifiers = LabelsItem.IsChecked ? ModifierLayout.Labels : ModifierLayout.Positional;
        SettingsStore.Save(SettingsStore.Load() with { Modifiers = Remote.Modifiers });
    }

    private void ShowTransfer(FileTransferState? state)
    {
        if (state is null)
        {
            transferTimer.Stop();
            TransferCard.Visibility = Visibility.Collapsed;
            return;
        }
        if (TransferCard.Visibility == Visibility.Collapsed && !transferTimer.IsRunning) transferTimer.Start();
        TransferTitle.Text = state.ItemCount == 1 ? $"Copying “{state.BatchName}” to the Mac" : $"Copying {state.ItemCount} items to the Mac";
        var detail = new List<string>();
        if (state.TotalBytes is not { } total) detail.Add("Preparing…");
        else
        {
            detail.Add($"{Size(state.BytesSent)} of {Size(total)}");
            if (state.ItemCount > 1) detail.Add($"item {state.ItemIndex} of {state.ItemCount}");
        }
        if (state.QueuedCount > 0) detail.Add($"{state.QueuedCount} more waiting");
        TransferDetail.Text = string.Join(" · ", detail);
        TransferProgress.IsIndeterminate = state.TotalBytes is not > 0;
        // The Mac confirms only after the last byte, so the bar waits just short of full until then.
        if (state.TotalBytes is > 0 and var bytes) TransferProgress.Value = Math.Min(99, 100.0 * state.BytesSent / bytes);
    }

    private void OnCancelTransfer(object sender, RoutedEventArgs e) => Remote.CancelTransfers();

    private static string? DescribeTransfer(FileTransferResult result)
    {
        var items = result.Items;
        switch (result.Outcome)
        {
            case FileTransferOutcome.Success:
                if (items.Count != 1) return $"Copied {items.Count} items to the Mac.";
                string final = items[0].Result.FinalName is { Length: > 0 } name ? name : items[0].Name;
                return final == items[0].Name ? $"Copied “{final}” to the Mac." : $"Copied “{items[0].Name}” to the Mac as “{final}”.";
            case FileTransferOutcome.PartialFailure:
                var failed = items.First(i => i.Result.Status != UploadStatus.Success);
                int copied = items.Count(i => i.Result.Status == UploadStatus.Success);
                string reason = Reason(failed.Result);
                return items.Count == 1 ? $"Couldn't copy “{failed.Name}” to the Mac{reason}."
                    : $"Copied {copied} of {items.Count} items. Couldn't copy “{failed.Name}”{reason}.";
            case FileTransferOutcome.Cancelled: return "Copying to the Mac was cancelled.";
            case FileTransferOutcome.NotAccepted: return "Nothing on the Mac accepted the files. Drop them on a Finder window or the desktop.";
            default: return null; // The ended overlay already explains a disconnect.
        }
    }

    private static string Reason(UploadResult result) => result.Status switch
    {
        UploadStatus.MacError => $" (Mac error {result.MacError})",
        UploadStatus.LocalError => " because it couldn't be read on this PC",
        UploadStatus.TimedOut => " because the Mac stopped responding",
        _ => "",
    };

    private static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return unit == 0 ? $"{bytes} bytes" : $"{value.ToString(value < 10 ? "0.0" : "0", System.Globalization.CultureInfo.CurrentCulture)} {units[unit]}";
    }
}
