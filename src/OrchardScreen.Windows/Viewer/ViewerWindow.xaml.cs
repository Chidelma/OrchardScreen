using System.Security.Authentication;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Diagnostics;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Desktop.Resources;
using OrchardScreen.Desktop.Sessions;
using OrchardScreen.Windows.Audio;
using OrchardScreen.Windows.Clipboard;
using OrchardScreen.Windows.Rendering;

namespace OrchardScreen.Windows;

/// <summary>One Mac. The window holds only the remote screen; the common commands are title bar buttons and the
/// rest live in its menu. In full screen a bar appears when the pointer rests at the top centre, or stays pinned.</summary>
public sealed partial class ViewerWindow : Window
{
    private readonly SavedHost host;
    private readonly DispatcherQueueTimer revealTimer, hideTimer, noticeTimer, resizeTimer, transferTimer, pictureTimer;
    private readonly ClipboardSync clipboard;
    private readonly ViewerConnection connection;
    private readonly ViewerViewModel viewModel;
    private bool closed, startPointerOnMenuClose, showingPointerNotice;
    private bool signInNeeded, keyboardReleased, active, placingWindow, barPinned;
    private readonly PictureSchedule pictures;

    internal SavedHost Host => host;
    /// <summary>Closed, though the session may still be cleaning up.</summary>
    internal bool IsClosed => closed;

    internal ViewerWindow(RfbSession session, SavedHost host, Settings settings, DesktopSize desktop, ViewerPlacement? placement)
    {
        connection = new(session);
        viewModel = new(settings);
        this.host = host;
        InitializeComponent();
        Root.Language = InterfaceText.Tag;
        SetMenuLabels();
        NativeWindow.SetAppIcon(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(ViewerTitleBar);
        Title = ViewerTitleBar.Title = FullScreenTitle.Text = host.DisplayName;
        ViewerTitleBar.Subtitle = host.Login;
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
            // The exit hint goes even from a pinned bar.
            BarHint.Visibility = Visibility.Collapsed;
            if (SessionMenu.IsOpen || barPinned) return;
            FullScreenBar.Visibility = Visibility.Collapsed;
        });
        noticeTimer = Timer(2500, () => Notice.Visibility = Visibility.Collapsed);
        pictureTimer = Timer((int)PictureSchedule.First.TotalMilliseconds, OnPictureTick);
        pictures = new(delay =>
        {
            pictureTimer.Interval = delay;
            pictureTimer.Start();
        }, pictureTimer.Stop, SavePictureAsync);
        resizeTimer = Timer(275, () =>
        {
            viewModel.WindowSettled(WindowDesktop());
        });
        AppWindow.Changed += OnAppWindowChanged;
        Remote.ViewportChanged += ScheduleResize;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (closed) return;
            if (args.PropertyName == nameof(ViewerViewModel.HasMultipleDisplays))
            {
                PointerItem.Visibility = viewModel.HasMultipleDisplays ? Visibility.Visible : Visibility.Collapsed;
                if (!viewModel.HasMultipleDisplays) Remote.StopDesktopPointer(Strings.ViewerPointerOneDisplay);
            }
            if (args.PropertyName == nameof(ViewerViewModel.Match))
            {
                SyncToolbar();
                ScheduleResize();
            }
        };
        viewModel.MatchRefused += () => ShowNotice(MatchWindowText.RefusedNotice, seconds: 8);
        viewModel.VideoStopped += () => Remote.StopDesktopPointer(Strings.ViewerPointerVideoStopped);
        viewModel.FitRequested += FitToMac;
        viewModel.ResizeExpected += Remote.ExpectResize;
        viewModel.ResizeFailed += error => ShowEnded(Errors.DescribeEnded(error, host), signIn: false);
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
        }), _ => SyncToolbar(), value => SettingsStore.Update(s => s with { SyncClipboard = value }));
        clipboard.ToggleCommand.CanExecuteChanged += (_, _) => { if (!closed) SyncToolbar(); };
        Remote.BeforePaste = clipboard.BeforePaste;
        SyncToolbar();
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
        Remote.TransferCompleted += result => { if (TransferText.Describe(result) is { } text) ShowNotice(text, seconds: 5); };
        Remote.DropRefused += () => ShowNotice(TransferText.Refused, seconds: 4);
        Remote.GotFocus += (_, _) => SetKeyboardReleased(false);
        Closed += async (_, _) =>
        {
            Remote.StopDesktopPointer();
            closed = true;
            await StopAsync();
        };
    }

    private void SetMenuLabels()
    {
        FullScreenItem.Text = Strings.ViewerFullScreen;
        ReleaseItem.Text = Strings.ViewerReleaseKeyboard;
        PointerItem.Text = Strings.ViewerMovePointer;
        FitItem.Text = Strings.ViewerFitWindow;
        ActualItem.Text = Strings.ViewerActualSize;
        ClipboardItem.Text = Strings.ViewerSyncClipboard;
        ModifierKeysItem.Text = Strings.ViewerModifierKeys;
        PositionalItem.Text = Strings.ViewerWindowsKeysByPosition;
        LabelsItem.Text = Strings.ViewerWindowsKeysByLabel;
        NewConnectionItem.Text = Strings.ViewerNewConnection;
        DisconnectItem.Text = Strings.ViewerDisconnect;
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
            if (!closed && connection.Current == session) update();
        });
        var scope = connection.Scope!;
        scope.Detach = () =>
        {
            pictures.Stop();
            resizeTimer.Stop();
            viewModel.Detach();
            clipboard.Detach();
            return Remote.Detach();
        };
        // The final row is written after the session has ended, so its errors are not tied to the current session.
        scope.Metrics = settings.SaveMetrics ? new MetricsRecorder(session, SettingsStore.MetricsDirectory,
            error => DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed) ShowNotice(ViewerText.MetricsSaveFailed(error), seconds: 4);
            })) : null;
        Remote.Attach(session, scope.Metrics);
        pictures.Start(ScreenPictures.Start(host));
        viewModel.Attach(session, desktop, settings.AllowDisplayResize, !settings.AllowDisplayResize, Dispatch, connection.Stopping);
        ScheduleResize();
        scope.StartAudio(error => Dispatch(() => ShowNotice(ViewerText.AudioStopped(error), seconds: 5)),
            (rate, channels, recordQueueDepth) => new WasapiPlayback(rate, channels, recordQueueDepth));
        clipboard.Attach(session);
        FocusRemote();
        scope.ReadUntilDisconnected(error => Dispatch(() => ShowEnded(Errors.DescribeEnded(error, host), signIn: false)));
    }

    private DesktopSize? WindowDesktop() =>
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } ? null : Remote.WindowDesktop;

    private void ScheduleResize()
    {
        resizeTimer.Stop();
        if (!closed && viewModel.WindowChanged(placingWindow))
        {
            resizeTimer.Start();
            Remote.ExpectResize();
        }
    }

    private void OnMatchWindow(object sender, RoutedEventArgs e) => viewModel.SelectMatch(MatchItem.IsChecked);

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
            resizeTimer.Stop();
            transferTimer.Stop();
            pictures.Stop();
            try { await clipboard.SettleAsync(); }
            finally { await connection.DisposeAsync(); }
        }
        finally { ((App)Application.Current).ViewerClosed(this); }
    }

    private void ShowEnded(string detail, bool signIn)
    {
        // The session can still end while the closed window cleans up, and its AppWindow is gone.
        if (closed) return;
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
        EndedTitle.Text = reconnecting
            ? ViewerText.Reconnecting(host.DisplayName)
            : Strings.ViewerDisconnected;
        EndedDetail.Visibility = reconnecting ? Visibility.Collapsed : Visibility.Visible;
        ReconnectBusy.IsActive = reconnecting;
        ReconnectButton.Content = signInNeeded ? Strings.ViewerSignIn : Strings.ViewerReconnect;
        ReconnectButton.IsEnabled = !reconnecting;
        CloseButton.Content = reconnecting ? Strings.CommonCancel : Strings.CommonClose;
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
            bool match = viewModel.Match.Checked;
            var desktop = match ? WindowDesktop() ?? viewModel.Current : viewModel.Current;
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
            if (error is AuthenticationException) ShowEnded(Strings.ViewerPasswordRejected, signIn: true);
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
        if (!Remote.ShowingVideo) { ShowNotice(Strings.ViewerPointerNeedsVideo); return; }
        if (!viewModel.HasMultipleDisplays) { ShowNotice(Strings.ViewerPointerNeedsDisplays); return; }
        SetKeyboardReleased(false);
        FocusRemote();
        try
        {
            if (!Remote.StartDesktopPointer()) return;
            SetKeyboardReleased(false);
            ShowNotice(Strings.ViewerPointerNotice, 4, pointerNotice: true);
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
        if (showingPointerNotice) Notice.Visibility = Visibility.Collapsed;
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
        ShowNotice(Strings.ViewerKeyboardReleasedNotice);
    }

    private void SetKeyboardReleased(bool value)
    {
        // Taking control back dismisses the "Keyboard released" notice.
        if (keyboardReleased && !value) Notice.Visibility = Visibility.Collapsed;
        keyboardReleased = value;
        ViewerTitleBar.Subtitle = Remote.DesktopPointerActive ? Strings.ViewerPointerActive
            : value ? Strings.ViewerKeyboardReleased : host.Login;
        ReleaseItem.Text = value ? Strings.ViewerResumeKeyboard : Strings.ViewerReleaseKeyboard;
        KeyboardButton.Style = (Style)Application.Current.Resources[value ? "AccentButtonStyle" : "SubtleButtonStyle"];
        ToolTipService.SetToolTip(KeyboardButton, value ? Strings.ViewerResumeKeyboardTip : Strings.ViewerReleaseKeyboardTip);
        AutomationProperties.SetName(KeyboardButton, ReleaseItem.Text);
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

    private void ShowNotice(string text, double seconds = 2.5, bool pointerNotice = false)
    {
        showingPointerNotice = pointerNotice;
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
        FullScreenItem.Text = full ? Strings.ViewerExitFullScreen : Strings.ViewerFullScreen;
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
        SettingsStore.Update(s => s with { Scale = Remote.ScaleMode });
        SyncToolbar();
    }

    private void OnSyncClipboard(object sender, RoutedEventArgs e) => clipboard.ToggleCommand.Execute(null);

    private void SyncToolbar()
    {
        FitButton.IsChecked = FitItem.IsChecked;
        ActualButton.IsChecked = ActualItem.IsChecked;
        var match = viewModel.Match;
        MatchItem.Text = match.Label;
        MatchItem.IsChecked = match.Checked;
        MatchButton.IsChecked = match.Checked;
        MatchButton.IsEnabled = MatchItem.IsEnabled = match.Enabled;
        MatchButton.Visibility = MatchItem.Visibility = match.Visible ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(MatchButton, match.ToolTip);
        ClipboardItem.IsChecked = clipboard.Enabled;
        ClipboardButton.IsChecked = BarClipboardButton.IsChecked = clipboard.Enabled;
        ClipboardItem.IsEnabled = ClipboardButton.IsEnabled = BarClipboardButton.IsEnabled = clipboard.ToggleCommand.CanExecute(null);
    }

    private void OnScaleButton(object sender, RoutedEventArgs e)
    {
        bool actual = ReferenceEquals(sender, ActualButton);
        (ActualItem.IsChecked, FitItem.IsChecked) = (actual, !actual);
        OnScale(sender, e);
        FocusRemote();
    }

    private void OnMatchButton(object sender, RoutedEventArgs e)
    {
        viewModel.SelectMatch(MatchButton.IsChecked == true);
        FocusRemote();
    }

    private void OnClipboardButton(object sender, RoutedEventArgs e)
    {
        clipboard.ToggleCommand.Execute(null);
        FocusRemote();
    }

    private void OnKeyboardButton(object sender, RoutedEventArgs e) => OnReleaseKeyboard(sender, e);

    private void OnPinBar(object sender, RoutedEventArgs e)
    {
        barPinned = PinButton.IsChecked == true;
        ToolTipService.SetToolTip(PinButton, barPinned ? Strings.ViewerUnpinBar : Strings.ViewerPinBar);
        FocusRemote();
    }

    private void OnPictureTick() => _ = pictures.TickAsync();

    private async Task SavePictureAsync(ScreenPictures.Writer writer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        if (await Remote.CapturePictureAsync(timeout.Token) is { } picture)
            await Task.Run(async () => writer.Save(await EncodePngAsync(picture)));
    }

    private static async Task<byte[]> EncodePngAsync(CapturedPicture picture)
    {
        using var memory = new MemoryStream();
        using var stream = memory.AsRandomAccessStream();
        var encoder = await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, global::Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
            (uint)picture.Width, (uint)picture.Height, 96, 96, picture.Pixels);
        await encoder.FlushAsync();
        return memory.ToArray();
    }

    private void OnKeys(object sender, RoutedEventArgs e)
    {
        Remote.Modifiers = LabelsItem.IsChecked ? ModifierLayout.Labels : ModifierLayout.Positional;
        SettingsStore.Update(s => s with { Modifiers = Remote.Modifiers });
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
        TransferTitle.Text = TransferText.Title(state);
        TransferDetail.Text = TransferText.Detail(state);
        var percent = TransferText.Percent(state);
        TransferProgress.IsIndeterminate = percent is null;
        if (percent is { } done) TransferProgress.Value = done;
    }

    private void OnCancelTransfer(object sender, RoutedEventArgs e) => Remote.CancelTransfers();
}
