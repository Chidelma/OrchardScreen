using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Resources;
using OrchardScreen.Desktop.Sessions;
using OrchardScreen.Linux.Clipboard;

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
    private bool closed;
    private readonly LinuxClipboardSync clipboard;
    private readonly DispatcherTimer noticeTimer = new(), transferTimer = new();
    private readonly PictureSchedule pictures;
    // The launcher's card picture: soon after the screen shows, then every half minute.
    private readonly DispatcherTimer pictureTimer = new();

    // Match window: the Mac's virtual display follows the window, one request at a time, after the size settles.
    private readonly DispatcherTimer resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(275) };
    private readonly ViewerViewModel viewModel;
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
        viewModel = new(settings);
        Host = host;
        Title = $"{host.DisplayName} — OrchardScreen";
        ToolbarTitle.Text = host.DisplayName;
        ToolbarSubtitle.Text = host.Login;
        pictures = new(delay =>
        {
            pictureTimer.Interval = delay;
            pictureTimer.Start();
        }, pictureTimer.Stop, SavePictureAsync);
        pictureTimer.Tick += (_, _) => _ = pictures.TickAsync();
        Remote.Modifiers = settings.Modifiers;
        // The right button belongs to the Mac, so the menu opens only from the shortcut.
        BuildMenu();
        Remote.LocalCommand += OnLocalCommand;
        clipboard = new(Clipboard!, settings.SyncClipboard, message => Dispatcher.UIThread.Post(() => ShowNotice(message, seconds: 4)),
            _ => Dispatcher.UIThread.Post(UpdateMenu), value => SettingsStore.Update(s => s with { SyncClipboard = value }));
        clipboard.ToggleCommand.CanExecuteChanged += (_, _) => { if (!closed) UpdateMenu(); };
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
            pictures.Stop();
        };
        Closed += async (_, _) =>
        {
            try
            {
                await using var listener = clipboard;
                try { await clipboard.SettleAsync(); }
                finally { await connection.DisposeAsync(); }
            }
            finally { ((App)Application.Current!).ViewerClosed(this); }
        };
        Opened += (_, _) => Remote.Focus();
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
            viewModel.WindowSettled(WindowDesktop());
        };
        viewModel.PropertyChanged += (_, args) =>
        {
            if (closed || args.PropertyName != nameof(ViewerViewModel.Match)) return;
            UpdateMenu();
            ScheduleResize();
        };
        viewModel.MatchRefused += () => ShowNotice(MatchWindowText.RefusedNotice, seconds: 8);
        viewModel.FitRequested += FitToMac;
        viewModel.ResizeExpected += () => Remote.ExpectResize(DesktopAnimations.Enabled);
        viewModel.ResizeFailed += error => ShowEnded(Errors.DescribeEnded(error, Host));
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
            pictures.Stop();
            resizeTimer.Stop();
            viewModel.Detach();
            clipboard.Detach();
            return Remote.Detach();
        };
        Remote.Attach(session);
        clipboard.Attach(session);
        pictures.Start(ScreenPictures.Start(Host));
        viewModel.Attach(session, desktop, settings.AllowDisplayResize, !viewModel.Match.Checked, Dispatch, connection.Stopping);
        ScheduleResize();
        void Dispatch(Action update) => Dispatcher.UIThread.Post(() => { if (!closed && connection.Current == session) update(); });
        scope.StartAudio(error => Dispatch(() => ShowNotice(ViewerText.AudioStopped(error), seconds: 5)),
            (rate, channels, recordQueueDepth) => new PulsePlayback(rate, channels, recordQueueDepth));
        scope.ReadUntilDisconnected(error => Dispatch(() => ShowEnded(Errors.DescribeEnded(error, Host))));
    }

    private DesktopSize? WindowDesktop() => WindowState == WindowState.Minimized ? null
        : DesktopSize.Match(Remote.Bounds.Width, Remote.Bounds.Height, RenderScaling, RenderScaling);

    private void ScheduleResize()
    {
        resizeTimer.Stop();
        if (!closed && viewModel.WindowChanged(placingWindow))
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
        clipboardItem.Click += (_, _) => clipboard.ToggleCommand.Execute(null);
        matchItem.Click += (_, _) => viewModel.SelectMatch(matchItem.IsChecked);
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
        var match = viewModel.Match;
        matchItem.Header = match.Label;
        matchItem.IsChecked = match.Checked;
        MatchButton.IsChecked = match.Checked;
        MatchButton.IsEnabled = matchItem.IsEnabled = match.Enabled;
        MatchButton.IsVisible = matchItem.IsVisible = match.Visible;
        ToolTip.SetTip(MatchButton, match.ToolTip);
        ClipboardButton.IsChecked = clipboard.Enabled;
        ClipboardButton.IsEnabled = clipboardItem.IsEnabled = clipboard.ToggleCommand.CanExecute(null);
    }

    private void OnMatchButton(object? sender, RoutedEventArgs e)
    {
        viewModel.SelectMatch(MatchButton.IsChecked == true);
        Remote.Focus();
    }

    private void OnClipboardButton(object? sender, RoutedEventArgs e)
    {
        clipboard.ToggleCommand.Execute(null);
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

    private async Task SavePictureAsync(ScreenPictures.Writer writer)
    {
        if (Remote.CapturePicture() is { } picture)
            await Task.Run(() => writer.Save(EncodePng(picture)));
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

    // The toolbar hides in full screen, and Escape and F11 go to the Mac, so the way out is shown once.
    private void ToggleFullScreen()
    {
        bool enter = WindowState != WindowState.FullScreen;
        WindowState = enter ? WindowState.FullScreen : WindowState.Normal;
        if (enter) ShowNotice(Strings.ViewerExitFullScreenHint, seconds: 4);
    }

    private void SetModifiers(ModifierLayout layout)
    {
        Remote.ReleaseInput();
        Remote.Modifiers = layout;
        SettingsStore.Update(s => s with { Modifiers = layout });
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
