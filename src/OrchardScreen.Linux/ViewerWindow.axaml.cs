using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using System.Runtime.InteropServices;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Linux.Clipboard;
using OrchardScreen.Media.Audio;
using OrchardScreen.Viewer.Clipboard;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Viewer.Resources;
using OrchardScreen.Viewer.Sessions;

namespace OrchardScreen.Linux;

/// <summary>One Mac. A toolbar holds the common commands, as in Screen Sharing, and hides in full screen;
/// Ctrl+Alt+Shift+M opens the session menu and Ctrl+Alt+Shift+F toggles full screen.</summary>
public sealed partial class ViewerWindow : Window
{
    private readonly ViewerConnection connection;
    private readonly MenuFlyout menu = new();
    // The picture always fits the window: Linux has no scrolling to reach the rest of an actual-size picture.
    private readonly MenuItem positionalItem = Item(Strings.ViewerLinuxKeysByPosition, "modifiers"),
        labelsItem = Item(Strings.ViewerLinuxKeysByLabel, "modifiers"),
        fullScreenItem = new() { InputGesture = Avalonia.Input.KeyGesture.Parse("Ctrl+Alt+Shift+F") },
        clipboardItem = new() { Header = Strings.ViewerSyncClipboard, ToggleType = MenuItemToggleType.CheckBox },
        matchItem = new() { Header = MatchWindowText.Label, ToggleType = MenuItemToggleType.CheckBox },
        disconnectItem = new() { Header = Strings.ViewerDisconnect };
    private bool closed, clipboardChanging;
    private readonly LinuxClipboardSync clipboard;
    private readonly DispatcherTimer noticeTimer = new(), transferTimer = new();
    private ScreenPictures.Writer? pictureWriter;
    // The launcher's card picture: soon after the screen shows, then every half minute.
    private readonly DispatcherTimer pictureTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    // Match window: the Mac's virtual display follows the window, one request at a time, after the size settles.
    private readonly DispatcherTimer resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(275) };
    private WindowResolution resolution = new(default);
    private RfbSession? displaySession;
    private Action? detachDisplayEvents;
    private bool placingWindow;

    public SavedHost Host { get; }
    /// <summary>Closing, though the session may still be cleaning up.</summary>
    public bool IsClosed => closed;

    // For the XAML loader only.
    public ViewerWindow() : this(null!, new SavedHost("", 5900, "", default), new Settings(), null) { }

    internal ViewerWindow(RfbSession session, SavedHost host, Settings settings, ViewerPlacement? placement)
    {
        InitializeComponent();
        connection = new(session);
        Host = host;
        Title = $"{host.DisplayName} — OrchardScreen";
        ToolbarTitle.Text = host.DisplayName;
        ToolbarSubtitle.Text = host.Login;
        pictureTimer.Tick += (_, _) => _ = SavePictureAsync();
        Remote.Modifiers = settings.Modifiers;
        // The right button belongs to the Mac, so the menu opens only from the shortcut.
        BuildMenu();
        Remote.LocalCommand += OnLocalCommand;
        clipboard = new(Clipboard!, settings.SyncClipboard, message => Dispatcher.UIThread.Post(() => ShowNotice(message, seconds: 4)),
            _ => Dispatcher.UIThread.Post(UpdateMenu), value => Save(s => s with { SyncClipboard = value }));
        Remote.BeforePaste = clipboard.BeforePaste;
        Activated += (_, _) => clipboard.Activated();
        // Short copies finish before the card would appear; slower ones show it after a moment.
        transferTimer.Interval = TimeSpan.FromMilliseconds(350);
        transferTimer.Tick += (_, _) =>
        {
            transferTimer.Stop();
            TransferCard.IsVisible = true;
        };
        Remote.TransferChanged += ShowTransfer;
        Remote.TransferCompleted += result => { if (TransferText.Describe(result) is { } text) ShowNotice(text, seconds: 5); };
        Remote.DropRefused += () => ShowNotice(TransferText.Refused, seconds: 4);
        Closing += (_, _) =>
        {
            closed = true;
            StopPictures();
        };
        Closed += async (_, _) =>
        {
            // Keeps the Mac's last copy pasteable after the window closes.
            await clipboard.SettleAsync();
            await connection.DisposeAsync();
            await clipboard.DisposeAsync();
            ((App)Application.Current!).ViewerClosed(this);
        };
        Opened += (_, _) => Remote.Focus();
        matchItem.IsChecked = settings.Resolution == DesktopResolution.MatchWindow;
        matchItem.IsVisible = settings.AllowDisplayResize;
        if (placement is { } initial)
        {
            // The handshake already asked for this size; the first real layout corrects any difference.
            placingWindow = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = initial.Position;
            (Width, Height) = (initial.Client.Width, initial.Client.Height + Toolbar.Height);
            Opened += (_, _) =>
            {
                placingWindow = false;
                ScheduleResize();
            };
        }
        resizeTimer.Tick += (_, _) =>
        {
            resizeTimer.Stop();
            resolution.Desired = WindowDesktop();
            SendResize();
        };
        Remote.SizeChanged += (_, _) => ScheduleResize();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            Toolbar.IsVisible = WindowState != WindowState.FullScreen;
            ScheduleResize();
        };
        UpdateMenu();
    }

    internal void Start(RfbSession session, Settings settings, DesktopSize desktop)
    {
        var scope = connection.Scope!;
        scope.Detach = () =>
        {
            StopPictures();
            DetachDisplay();
            clipboard.Detach();
            return Remote.Detach();
        };
        Remote.Attach(session);
        clipboard.Attach(session);
        (matchItem.IsEnabled, matchItem.Header) = (true, MatchWindowText.Label);
        UpdateMenu();
        pictureWriter = ScreenPictures.Start(Host);
        pictureTimer.Interval = TimeSpan.FromSeconds(5);
        if (pictureWriter is not null) pictureTimer.Start();
        AttachDisplay(session, desktop, fitFirstLayout: !matchItem.IsChecked);
        void Dispatch(Action update) => Dispatcher.UIThread.Post(() => { if (connection.Current == session) update(); });
        scope.Audio = new SessionAudio(session, error => Dispatch(() => ShowNotice(error, seconds: 5)), null,
            (rate, channels, recordQueueDepth) => new PulsePlayback(rate, channels, recordQueueDepth));
        scope.StartReader(async token =>
        {
            try
            {
                while (true) await session.ReadMessageAsync(token);
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) Dispatch(() => ShowEnded(Errors.DescribeEnded(error, Host)));
            }
        });
    }

    private DesktopSize? WindowDesktop() => WindowState == WindowState.Minimized ? null
        : DesktopSize.Match(Remote.Bounds.Width, Remote.Bounds.Height, RenderScaling, RenderScaling);

    private void ScheduleResize()
    {
        resizeTimer.Stop();
        resolution.Desired = null;
        if (!placingWindow && Matching && displaySession is not null)
        {
            resizeTimer.Start();
            Remote.ExpectResize(DesktopAnimations.Enabled);
        }
    }

    /// <summary>Sizes the window so the Mac's screen fills it at 1:1, or at the largest scale that fits 90% of
    /// the screen's work area.</summary>
    private void FitToMac(int width, int height)
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen) return;
        var area = screen.WorkingArea;
        double scale = Math.Min(1, Math.Min(area.Width * 0.9 / width, area.Height * 0.9 / height));
        (Width, Height) = (width * scale / screen.Scaling, height * scale / screen.Scaling + (Toolbar.IsVisible ? Toolbar.Height : 0));
    }

    // The same order as the Windows viewer: the session's layout confirms each request, and media decides which
    // display this session owns, so a resize waits while either is still settling.
    private void AttachDisplay(RfbSession session, DesktopSize desktop, bool fitFirstLayout)
    {
        displaySession = session;
        resolution = new(desktop);
        void Confirm(DisplayLayout layout)
        {
            var region = session.SessionDisplay(layout);
            if (!session.DisplayRequestPending) resolution.Confirm(DesktopSize.From(region));
            if (!fitFirstLayout) return;
            fitFirstLayout = false;
            var pixels = layout.Displays.FirstOrDefault(d => d.Id == region.DisplayId)?.ScaledBounds ?? region.Pixels;
            FitToMac(pixels.Width, pixels.Height);
        }
        if (session.Layout is { } initial) Confirm(initial);
        void Dispatch(Action action) => Dispatcher.UIThread.Post(() => { if (session == displaySession) action(); });
        void LayoutChanged(DisplayLayout layout) => Dispatch(() =>
        {
            Confirm(layout);
            SendResize();
        });
        MediaSession? observed = null;
        void Settled() => Dispatch(SendResize);
        void Reconfirm()
        {
            if (!session.DisplayRequestPending && session.Layout is { } current) Confirm(current);
            SendResize();
        }
        void StateChanged(MediaState state) => Dispatch(Reconfirm);
        void MediaStarted(MediaSession media) => Dispatch(() =>
        {
            if (session.Media != media || ReferenceEquals(observed, media)) return;
            if (observed is not null) observed.StateChanged -= StateChanged;
            observed = media;
            media.StateChanged += StateChanged;
            ShowMatchAvailability(media);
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

    /// <summary>Without High-Performance mode the Mac keeps its own screen and ignores display sizes, so Match
    /// window is greyed out for the session. A later media retry that the Mac accepts turns it back on.</summary>
    private void ShowMatchAvailability(MediaSession media)
    {
        bool refused = MatchWindowText.Refused(media);
        if (refused != matchItem.IsEnabled) return;
        (matchItem.IsEnabled, matchItem.Header) = (!refused, refused ? MatchWindowText.RefusedLabel : MatchWindowText.Label);
        UpdateMenu();
        if (!refused) ScheduleResize();
        else
        {
            resizeTimer.Stop();
            if (matchItem.IsChecked) ShowNotice(MatchWindowText.RefusedNotice, seconds: 8);
        }
    }

    private bool Matching => matchItem.IsChecked && matchItem.IsEnabled;

    private void DetachDisplay()
    {
        resizeTimer.Stop();
        if (displaySession?.Layout is { } last) resolution.Confirm(DesktopSize.From(displaySession.SessionDisplay(last)));
        displaySession = null;
        detachDisplayEvents?.Invoke();
        detachDisplayEvents = null;
    }

    private async void SendResize()
    {
        if (!Matching || displaySession is not { } session) return;
        if (resolution.TakeRequest(session.IsMediaBusy || session.DisplayRequestPending) is not { } size) return;
        Remote.ExpectResize(DesktopAnimations.Enabled);
        try
        {
            await session.SetDisplaySizeAsync(size.RenderWidth, size.RenderHeight,
                size.LogicalWidth, size.LogicalHeight, connection.Stopping);
        }
        catch (Exception error)
        {
            if (displaySession == session && !connection.Stopping.IsCancellationRequested)
                ShowEnded(Errors.DescribeEnded(error, Host));
        }
    }

    private void ToggleMatch()
    {
        if (matchItem.IsChecked) resolution.ResetRequest();
        UpdateMenu();
        ScheduleResize();
    }

    private void ShowTransfer(FileTransferState? state)
    {
        if (state is null)
        {
            transferTimer.Stop();
            TransferCard.IsVisible = false;
            return;
        }
        if (!TransferCard.IsVisible && !transferTimer.IsEnabled) transferTimer.Start();
        TransferTitle.Text = TransferText.Title(state);
        TransferDetail.Text = TransferText.Detail(state);
        var percent = TransferText.Percent(state);
        TransferProgress.IsIndeterminate = percent is null;
        if (percent is { } done) TransferProgress.Value = done;
    }

    private void OnCancelTransfer(object? sender, RoutedEventArgs e) => Remote.CancelTransfers();

    private void ShowNotice(string message, int seconds)
    {
        NoticeText.Text = message;
        Notice.IsVisible = true;
        noticeTimer.Stop();
        noticeTimer.Interval = TimeSpan.FromSeconds(seconds);
        noticeTimer.Tick -= HideNotice;
        noticeTimer.Tick += HideNotice;
        noticeTimer.Start();
    }

    private void HideNotice(object? sender, EventArgs e)
    {
        noticeTimer.Stop();
        Notice.IsVisible = false;
    }

    private void ShowEnded(string message)
    {
        if (closed) return;
        _ = connection.EndSession();
        EndedText.Text = message;
        Ended.IsVisible = true;
        SignInButton.Focus();
    }

    private void OnLocalCommand(LocalCommand command)
    {
        switch (command)
        {
            case LocalCommand.ToggleFullScreen: ToggleFullScreen(); break;
            case LocalCommand.ShowMenu: ShowMenu(); break;
            case LocalCommand.ReleaseInput: Remote.ReleaseInput(); break;
        }
    }

    private static MenuItem Item(string header, string group) =>
        new() { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = group };

    private void BuildMenu()
    {
        positionalItem.Click += (_, _) => SetModifiers(ModifierLayout.Positional);
        labelsItem.Click += (_, _) => SetModifiers(ModifierLayout.Labels);
        fullScreenItem.Click += (_, _) => ToggleFullScreen();
        clipboardItem.Click += (_, _) => ToggleClipboard();
        matchItem.Click += (_, _) => ToggleMatch();
        disconnectItem.Click += (_, _) => Disconnect();
        menu.Items.Add(matchItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(positionalItem);
        menu.Items.Add(labelsItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(clipboardItem);
        menu.Items.Add(fullScreenItem);
        menu.Items.Add(disconnectItem);
        menu.Closed += (_, _) => Remote.Focus();
    }

    private void ShowMenu()
    {
        UpdateMenu();
        menu.ShowAt(Remote, showAtPointer: false);
    }

    private void UpdateMenu()
    {
        positionalItem.IsChecked = Remote.Modifiers == ModifierLayout.Positional;
        labelsItem.IsChecked = Remote.Modifiers == ModifierLayout.Labels;
        fullScreenItem.Header = WindowState == WindowState.FullScreen ? Strings.ViewerExitFullScreen : Strings.ViewerFullScreen;
        clipboardItem.IsChecked = clipboard.Enabled;
        // The toolbar shows the menu's state, which stays the one source of truth.
        (MatchButton.IsChecked, MatchButton.IsEnabled, MatchButton.IsVisible) = (matchItem.IsChecked, matchItem.IsEnabled, matchItem.IsVisible);
        ToolTip.SetTip(MatchButton, MatchWindowText.ToolTip(matchItem.IsEnabled));
        ClipboardButton.IsChecked = clipboard.Enabled;
        ClipboardButton.IsEnabled = clipboardItem.IsEnabled = !clipboardChanging;
    }

    private void OnMatchButton(object? sender, RoutedEventArgs e)
    {
        matchItem.IsChecked = MatchButton.IsChecked == true;
        ToggleMatch();
        Remote.Focus();
    }

    private void OnClipboardButton(object? sender, RoutedEventArgs e)
    {
        ToggleClipboard();
        Remote.Focus();
    }

    private void OnFullScreenButton(object? sender, RoutedEventArgs e)
    {
        ToggleFullScreen();
        Remote.Focus();
    }

    private void OnMoreButton(object? sender, RoutedEventArgs e)
    {
        UpdateMenu();
        menu.ShowAt(MoreButton);
    }

    private void OnDisconnectButton(object? sender, RoutedEventArgs e) => Disconnect();

    private void StopPictures()
    {
        pictureTimer.Stop();
        pictureWriter?.Dispose();
        pictureWriter = null;
    }

    private async Task SavePictureAsync()
    {
        if (pictureWriter is not { } writer) return;
        pictureTimer.Stop();
        try
        {
            if (!writer.CanCapture()) return;
            if (Remote.CapturePicture() is { } picture)
                await Task.Run(() => writer.Save(EncodePng(picture)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally
        {
            if (writer == pictureWriter && writer.IsActive)
            {
                pictureTimer.Interval = TimeSpan.FromSeconds(30);
                pictureTimer.Start();
            }
        }
    }

    internal static byte[] EncodePng((int Width, int Height, byte[] Pixels) picture)
    {
        var (width, height, pixels) = ScreenPictures.Shrink(picture.Pixels, picture.Width, picture.Height, picture.Width * 4);
        using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var target = bitmap.Lock())
        {
            for (int y = 0; y < height; y++)
                Marshal.Copy(pixels, y * width * 4, target.Address + y * target.RowBytes, width * 4);
        }
        using var png = new MemoryStream();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        return png.ToArray();
    }

    // Until the Mac answers, Enabled still shows the old state, so a second click would ask for the same change.
    private async void ToggleClipboard()
    {
        if (clipboardChanging) return;
        clipboardChanging = true;
        UpdateMenu();
        // The preference saves the choice once the Mac accepted it.
        try { await clipboard.SetEnabledAsync(!clipboard.Enabled); }
        catch (Exception error) { ShowNotice(ClipboardState.ErrorNotice(error), seconds: 4); }
        finally { clipboardChanging = false; }
        UpdateMenu();
    }

    // The toolbar hides in full screen, and Escape and F11 go to the Mac, so the way out is shown once.
    private void ToggleFullScreen()
    {
        bool enter = WindowState != WindowState.FullScreen;
        WindowState = enter ? WindowState.FullScreen : WindowState.Normal;
        if (enter) ShowNotice(Strings.ViewerExitFullScreenHint, seconds: 4);
    }

    private static void Save(Func<Settings, Settings> change) => SettingsStore.Save(change(SettingsStore.Load()));

    private void SetModifiers(ModifierLayout layout)
    {
        Remote.ReleaseInput();
        Remote.Modifiers = layout;
        Save(s => s with { Modifiers = layout });
    }

    private void Disconnect()
    {
        ((App)Application.Current!).ShowLauncher();
        Close();
    }

    private void OnSignIn(object? sender, RoutedEventArgs e)
    {
        ((App)Application.Current!).ShowLauncher(Host, focusPassword: false);
        Close();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
