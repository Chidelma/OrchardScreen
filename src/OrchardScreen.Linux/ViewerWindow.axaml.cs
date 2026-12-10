using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Linux.Clipboard;
using OrchardScreen.Media.Audio;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Viewer.Sessions;

namespace OrchardScreen.Linux;

/// <summary>One Mac. Ctrl+Alt+Shift+M opens the session menu; Ctrl+Alt+Shift+F toggles full screen.</summary>
public sealed partial class ViewerWindow : Window
{
    private readonly ViewerConnection connection;
    private readonly MenuFlyout menu = new();
    private readonly MenuItem fitItem = Item("Fit to window", "scale"), actualItem = Item("Actual size", "scale"),
        positionalItem = Item("Alt → Command, Super → Option", "modifiers"), labelsItem = Item("Alt → Option, Super → Command", "modifiers"),
        fullScreenItem = new() { InputGesture = Avalonia.Input.KeyGesture.Parse("Ctrl+Alt+Shift+F") },
        clipboardItem = new() { Header = "Sync clipboard", ToggleType = MenuItemToggleType.CheckBox },
        disconnectItem = new() { Header = "Disconnect" };
    private bool closed;
    private readonly LinuxClipboardSync clipboard;
    private readonly DispatcherTimer noticeTimer = new(), transferTimer = new();

    public SavedHost Host { get; }

    // For the XAML loader only.
    public ViewerWindow() : this(null!, new SavedHost("", 5900, "", default), new Settings()) { }

    internal ViewerWindow(RfbSession session, SavedHost host, Settings settings)
    {
        InitializeComponent();
        connection = new(session);
        Host = host;
        Title = $"{host.DisplayName} — OrchardScreen";
        Remote.Scale = settings.Scale;
        Remote.Modifiers = settings.Modifiers;
        // The right button belongs to the Mac, so the menu opens only from the shortcut.
        BuildMenu();
        Remote.LocalCommand += OnLocalCommand;
        clipboard = new(Clipboard!, settings.SyncClipboard, message => Dispatcher.UIThread.Post(() => ShowNotice(message, seconds: 4)),
            _ => Dispatcher.UIThread.Post(UpdateMenu));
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
        Closing += (_, _) => closed = true;
        Closed += async (_, _) =>
        {
            // Keeps the Mac's last copy pasteable after the window closes.
            await clipboard.SettleAsync();
            await connection.DisposeAsync();
            await clipboard.DisposeAsync();
            ((App)Application.Current!).ViewerClosed(this);
        };
        Opened += (_, _) => Remote.Focus();
        UpdateMenu();
    }

    internal void Start(RfbSession session, Settings settings, DesktopSize desktop)
    {
        var scope = connection.Scope!;
        scope.Detach = () =>
        {
            clipboard.Detach();
            Remote.Detach();
        };
        Remote.Attach(session);
        clipboard.Attach(session);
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
                if (!token.IsCancellationRequested) Dispatch(() => ShowEnded(Errors.DescribeEnded(error, Host), signIn: false));
            }
        });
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

    private void ShowEnded(string message, bool signIn)
    {
        if (closed) return;
        _ = connection.EndSession();
        EndedText.Text = message;
        SignInButton.IsVisible = true;
        SignInButton.Content = signIn ? "Sign in again" : "Reconnect";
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
        fitItem.Click += (_, _) => SetScale(ScaleMode.Fit);
        actualItem.Click += (_, _) => SetScale(ScaleMode.Actual);
        positionalItem.Click += (_, _) => SetModifiers(ModifierLayout.Positional);
        labelsItem.Click += (_, _) => SetModifiers(ModifierLayout.Labels);
        fullScreenItem.Click += (_, _) => ToggleFullScreen();
        clipboardItem.Click += (_, _) => ToggleClipboard();
        disconnectItem.Click += (_, _) => Disconnect();
        menu.Items.Add(fitItem);
        menu.Items.Add(actualItem);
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
        fitItem.IsChecked = Remote.Scale == ScaleMode.Fit;
        actualItem.IsChecked = Remote.Scale == ScaleMode.Actual;
        positionalItem.IsChecked = Remote.Modifiers == ModifierLayout.Positional;
        labelsItem.IsChecked = Remote.Modifiers == ModifierLayout.Labels;
        fullScreenItem.Header = WindowState == WindowState.FullScreen ? "Exit full screen" : "Full screen";
        clipboardItem.IsChecked = clipboard.Enabled;
    }

    private async void ToggleClipboard()
    {
        bool enable = !clipboard.Enabled;
        try
        {
            await clipboard.SetEnabledAsync(enable);
            Save(s => s with { SyncClipboard = enable });
        }
        catch (Exception error) { ShowNotice($"Clipboard: {error.Message}", seconds: 4); }
        UpdateMenu();
    }

    private void ToggleFullScreen() =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;

    private static void Save(Func<Settings, Settings> change) => SettingsStore.Save(change(SettingsStore.Load()));

    private void SetScale(ScaleMode scale)
    {
        Remote.Scale = scale;
        Save(s => s with { Scale = scale });
    }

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
