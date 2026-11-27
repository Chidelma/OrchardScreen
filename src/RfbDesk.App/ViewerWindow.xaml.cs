using System.Runtime.InteropServices;
using System.Security.Authentication;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using RfbDesk.App.Remote;
using RfbDesk.Protocol;

namespace RfbDesk.App;

/// <summary>One Mac. The window holds only the remote screen; commands live in the title bar menu,
/// or in full screen in a bar that appears when the pointer rests at the top centre.</summary>
public sealed partial class ViewerWindow : Window
{
    private readonly SavedHost host;
    private readonly DispatcherQueueTimer revealTimer, hideTimer, noticeTimer;
    private RfbSession session;
    private CancellationTokenSource reading = new();
    private bool closing, signInNeeded;

    public ViewerWindow(RfbSession session, SavedHost host)
    {
        this.session = session;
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

        Remote.LocalCommand += OnLocalCommand;
        Closed += (_, _) => Stop();
        Start();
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

    private void Start()
    {
        Remote.Attach(session);
        var current = session;
        var token = reading.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true) await current.ReadMessageAsync(token);
            }
            catch (Exception error) when (!closing && !token.IsCancellationRequested)
            {
                DispatcherQueue.TryEnqueue(() => ShowEnded(Errors.Describe(error, host), signIn: false));
            }
            catch { }
        });
    }

    private void Stop()
    {
        closing = true;
        reading.Cancel();
        Remote.Detach();
        _ = session.DisposeAsync();
        ((App)Application.Current).ViewerClosed(this);
    }

    private void ShowEnded(string detail, bool signIn)
    {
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
        string? password = signInNeeded ? null : CredentialStore.Read(host);
        if (password == null)
        {
            ((App)Application.Current).ShowLauncher(host, focusPassword: true);
            Close();
            return;
        }
        ReconnectButton.IsEnabled = false;
        ReconnectBusy.IsActive = true;
        var next = new RfbSession(new ConnectionOptions(host.Host, host.User, host.Port));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await next.ConnectAsync(_ => ValueTask.FromResult<string?>(password), timeout.Token);
            await session.DisposeAsync();
            session = next;
            reading = new();
            EndedOverlay.Visibility = Visibility.Collapsed;
            Start();
        }
        catch (Exception error)
        {
            await next.DisposeAsync();
            if (error is AuthenticationException) ShowEnded("The Mac rejected the saved password. Sign in again to update it.", signIn: true);
            else ShowEnded(Errors.Describe(error, host), signIn: false);
        }
        finally { ReconnectBusy.IsActive = false; }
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

    private void OnReleaseKeyboard(object sender, RoutedEventArgs e) => ReleaseKeyboard();

    private void ReleaseKeyboard()
    {
        if (IsFullScreen) ToggleFullScreen();
        MenuButton.Focus(FocusState.Programmatic);
        ShowNotice("Keyboard released. Click the screen to control the Mac again.");
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
        noticeTimer.Stop();
        noticeTimer.Start();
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
    private void OnMenuClosed(object? sender, object e) { if (IsFullScreen) hideTimer.Start(); }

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
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsFullScreen || FullScreenBar.Visibility == Visibility.Visible) return;
        var p = e.GetCurrentPoint(Root).Position;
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

    private void OnScale(object sender, RoutedEventArgs e) =>
        Remote.ScaleMode = ActualItem.IsChecked ? ScaleMode.Actual : ScaleMode.Fit;

    private void OnKeys(object sender, RoutedEventArgs e) =>
        Remote.Modifiers = LabelsItem.IsChecked ? ModifierLayout.Labels : ModifierLayout.Positional;
}
