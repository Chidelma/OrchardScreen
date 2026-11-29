using System.Runtime.InteropServices;
using System.Security.Authentication;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml;
using RfbDesk.Client;
using RfbDesk.Viewer.Diagnostics;
using RfbDesk.Viewer.Input;
using RfbDesk.Viewer.Rendering;
using RfbDesk.Viewer.Sessions;
using RfbDesk.Windows.Clipboard;
using RfbDesk.Windows.Rendering;

namespace RfbDesk.Windows;

/// <summary>One Mac. The window holds only the remote screen; commands live in the title bar menu,
/// or in full screen in a bar that appears when the pointer rests at the top centre.</summary>
public sealed partial class ViewerWindow : Window
{
    private readonly SavedHost host;
    private readonly DispatcherQueueTimer revealTimer, hideTimer, noticeTimer;
    private readonly ClipboardSync clipboard;
    private readonly ViewerConnection connection;
    private bool signInNeeded, keyboardReleased, active;

    internal SavedHost Host => host;

    internal ViewerWindow(RfbSession session, SavedHost host, Settings settings)
    {
        connection = new(session);
        this.host = host;
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(ViewerTitleBar);
        Title = ViewerTitleBar.Title = FullScreenTitle.Text = host.DisplayName;
        ViewerTitleBar.Subtitle = host.Login;
        FitToMac(session.Framebuffer.Width, session.Framebuffer.Height);

        revealTimer = Timer(400, () => FullScreenBar.Visibility = Visibility.Visible);
        hideTimer = Timer(250, () => { if (!SessionMenu.IsOpen) FullScreenBar.Visibility = Visibility.Collapsed; });
        noticeTimer = Timer(2500, () => Notice.Visibility = Visibility.Collapsed);
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);

        Remote.ScaleMode = settings.Scale;
        Remote.Modifiers = settings.Modifiers;
        ActualItem.IsChecked = settings.Scale == ScaleMode.Actual;
        FitItem.IsChecked = !ActualItem.IsChecked;
        LabelsItem.IsChecked = settings.Modifiers == ModifierLayout.Labels;
        PositionalItem.IsChecked = !LabelsItem.IsChecked;

        clipboard = new(WinRT.Interop.WindowNative.GetWindowHandle(this)) { Enabled = settings.SyncClipboard };
        ClipboardItem.IsChecked = settings.SyncClipboard;
        clipboard.Notice += text => ShowNotice(text, seconds: 4);
        // Windows → Mac when the window comes forward, Mac → Windows when it goes back.
        Activated += (_, e) =>
        {
            active = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!active) clipboard.Deactivated();
            else
            {
                clipboard.Activated();
                // A notice raised while the window was in the background starts counting now.
                if (Notice.Visibility == Visibility.Visible && !noticeTimer.IsRunning) noticeTimer.Start();
            }
        };

        Remote.LocalCommand += OnLocalCommand;
        Remote.GotFocus += (_, _) => SetKeyboardReleased(false);
        Closed += async (_, _) => await StopAsync();
    }

    private DispatcherQueueTimer Timer(int milliseconds, Action tick)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => tick();
        return timer;
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    /// <summary>Sizes the window so the Mac's screen fills it at 1:1, or at the largest scale
    /// that fits 90% of the work area, with no black bars.</summary>
    private void FitToMac(int width, int height)
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int titleBar = (int)Math.Ceiling(32 * GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0);
        double scale = Math.Min(1, Math.Min(area.Width * 0.9 / width, (area.Height * 0.9 - titleBar) / height));
        AppWindow.ResizeClient(new((int)(width * scale), (int)(height * scale) + titleBar));
    }

    internal void Start(RfbSession session, Settings settings)
    {
        void Dispatch(Action update) => DispatcherQueue.TryEnqueue(() =>
        {
            if (connection.Current == session) update();
        });
        PerfLog? CreateLog() => settings.PerfLog ? new PerfLog(Path.Combine(SettingsStore.Folder, "perf.log"),
            session.Framebuffer.Width, session.Framebuffer.Height,
            MonitorRefresh.ForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)),
            error => Dispatch(() => ShowNotice($"Performance log: {error}", seconds: 4))) : null;
        SessionMetrics? CreateMetrics() => settings.SessionMetrics ? new SessionMetrics(session, Path.Combine(SettingsStore.Folder, "metrics"),
            error => Dispatch(() => ShowNotice($"Connection metrics: {error}", seconds: 4))) : null;
        Remote.Attach(session, CreateLog, CreateMetrics);
        clipboard.Attach(session);
        FocusRemote();
        var token = connection.Stopping;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true) await session.ReadMessageAsync(token);
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) Dispatch(() => ShowEnded(Errors.Describe(error, host), signIn: false));
            }
        });
    }

    private async Task StopAsync()
    {
        try
        {
            using var listener = clipboard;
            revealTimer.Stop();
            hideTimer.Stop();
            noticeTimer.Stop();
            // Detach drains key and button releases while the connection can still send them.
            Remote.Detach();
        }
        finally
        {
            try { await connection.DisposeAsync(); }
            finally { ((App)Application.Current).ViewerClosed(this); }
        }
    }

    private void ShowEnded(string detail, bool signIn)
    {
        clipboard.Detach();
        Remote.Detach();
        signInNeeded = signIn || CredentialStore.Read(host) == null;
        EndedDetail.Text = detail;
        ReconnectButton.Content = signInNeeded ? "Sign in…" : "Reconnect";
        ReconnectButton.IsEnabled = true;
        EndedOverlay.Visibility = Visibility.Visible;
        ReconnectButton.Focus(FocusState.Programmatic);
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
        ReconnectButton.IsEnabled = false;
        ReconnectBusy.IsActive = true;
        try
        {
            var settings = SettingsStore.Load();
            var next = new RfbSession(new ConnectionOptions(host.Host, host.User, host.Port, Depth: settings.Depth, Media: settings.Video));
            await connection.ReconnectAsync(next, ct => next.ConnectAsync(_ => ValueTask.FromResult<string?>(password), ct),
                session =>
                {
                    EndedOverlay.Visibility = Visibility.Collapsed;
                    Start(session, SettingsStore.Load());
                });
        }
        catch (Exception error)
        {
            if (connection.Current is null) return;
            if (error is AuthenticationException) ShowEnded("The Mac rejected the saved password. Sign in again to update it.", signIn: true);
            else ShowEnded(Errors.Describe(error, host), signIn: false);
        }
        finally
        {
            if (connection.Current is not null) ReconnectBusy.IsActive = false;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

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
            case LocalCommand.ReleaseInput: ReleaseKeyboard(); break;
        }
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
        if (IsFullScreen) ToggleFullScreen();
        SetKeyboardReleased(true);
        MenuButton.Focus(FocusState.Programmatic);
        ShowNotice("Keyboard released. Click the screen to control the Mac again.");
    }

    private void SetKeyboardReleased(bool value)
    {
        keyboardReleased = value;
        ViewerTitleBar.Subtitle = value ? "Keyboard released · Click the screen to control" : host.Login;
        ReleaseItem.Text = value ? "Control Mac" : "Release keyboard";
        ReleaseItem.KeyboardAcceleratorTextOverride = value ? "" : "Ctrl+Alt+Shift+G";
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

    private void OnMenuOpened(object? sender, object e) => hideTimer.Stop();
    private void OnMenuClosed(object? sender, object e)
    {
        if (IsFullScreen) hideTimer.Start();
        FocusRemote();
    }

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void OnToggleFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        bool full = !IsFullScreen;
        AppWindow.SetPresenter(full ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        ViewerTitleBar.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        FullScreenItem.Text = full ? "Exit full screen" : "Full screen";
        Remote.CaptureSystemKeys = full;
        // Show the way out once; afterwards the bar waits at the top centre.
        FullScreenBar.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        if (full) { hideTimer.Interval = TimeSpan.FromSeconds(2); hideTimer.Start(); }
        FocusRemote();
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

    private void OnSyncClipboard(object sender, RoutedEventArgs e)
    {
        clipboard.Enabled = ClipboardItem.IsChecked;
        SettingsStore.Save(SettingsStore.Load() with { SyncClipboard = clipboard.Enabled });
    }

    private void OnKeys(object sender, RoutedEventArgs e)
    {
        Remote.Modifiers = LabelsItem.IsChecked ? ModifierLayout.Labels : ModifierLayout.Positional;
        SettingsStore.Save(SettingsStore.Load() with { Modifiers = Remote.Modifiers });
    }
}
