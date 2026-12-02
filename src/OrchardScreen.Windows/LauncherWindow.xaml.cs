using System.Diagnostics;
using System.Security.Authentication;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Sessions;
using Windows.System;

namespace OrchardScreen.Windows;

/// <summary>Saved Macs as one-click cards, a form for a new one, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling, focusFirstRecent;
    private SavedHost? menuHost;
    private LauncherForm form;
    private static readonly DesktopResolution[] Resolutions =
        [DesktopResolution.MatchWindow, DesktopResolution.FullHd, DesktopResolution.Retina2x, DesktopResolution.UltraHd];

    public LauncherWindow()
    {
        InitializeComponent();
        NativeWindow.SetAppIcon(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        PlaceAtCentre(width: 520, height: 680);
        LoadSettings();
        ShowRecent();
        Activated += FocusFirstStep;
        Closed += async (_, _) => await connection.DisposeAsync();
    }

    private List<SavedHost> Recent => RecentList.ItemsSource as List<SavedHost> ?? [];

    private void PlaceAtCentre(double width, double height)
    {
        double scale = NativeWindow.Scale(this);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(width * scale), area.Width), h = Math.Min((int)(height * scale), area.Height);
        AppWindow.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    private void LoadSettings()
    {
        var settings = SettingsStore.Load();
        ResolutionBox.SelectedIndex = Math.Max(0, Array.IndexOf(Resolutions, settings.Resolution));
        VideoSwitch.IsOn = settings.Video;
        DepthBox.SelectedIndex = settings.Depth == PixelDepth.Bits16 ? 1 : 0;
        MetricsSwitch.IsOn = settings.SessionMetrics;
        ResolutionBox.SelectionChanged += (_, _) =>
        {
            if (ResolutionBox.SelectedIndex >= 0) Save(s => s with { Resolution = Resolutions[ResolutionBox.SelectedIndex] });
        };
        VideoSwitch.Toggled += (_, _) => Save(s => s with { Video = VideoSwitch.IsOn });
        DepthBox.SelectionChanged += (_, _) => Save(s => s with
        {
            Depth = DepthBox.SelectedIndex == 1 ? PixelDepth.Bits16 : PixelDepth.Bits32
        });
        MetricsSwitch.Toggled += (_, _) => Save(s => s with { SessionMetrics = MetricsSwitch.IsOn });
    }

    private static void Save(Func<Settings, Settings> change) => SettingsStore.Save(change(SettingsStore.Load()));

    private void OnOpenMetrics(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsStore.MetricsFolder);
        Process.Start(new ProcessStartInfo(SettingsStore.MetricsFolder) { UseShellExecute = true });
    }

    private void OnShowSettings(object sender, RoutedEventArgs e) => ShowSettings(true);
    private void OnBack(TitleBar sender, object args) => ShowSettings(false);

    private void OnBackKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ShowSettings(false);
    }

    private void ShowSettings(bool show)
    {
        if (SettingsPage.Visibility == (show ? Visibility.Visible : Visibility.Collapsed)) return;
        HomePage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        SettingsPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        AppTitleBar.IsBackButtonVisible = show;
        if (show)
        {
            HideError();
            ResolutionBox.Focus(FocusState.Programmatic);
        }
        else FocusFirstStep();
    }

    public void ShowHome() => ShowSettings(false);

    private void FocusFirstStep(object sender, WindowActivatedEventArgs e)
    {
        Activated -= FocusFirstStep;
        FocusFirstStep();
    }

    /// <summary>Enter reconnects to the most recent Mac; without one, typing starts in the form.</summary>
    private void FocusFirstStep()
    {
        if (Recent.Count > 0)
        {
            // The cards may not exist yet on the first activation; the first one focuses itself once loaded.
            if (FirstRecentCard() is { } card) card.Focus(FocusState.Programmatic);
            else focusFirstRecent = true;
            return;
        }
        Control target = AddressBox.Text.Length == 0 ? AddressBox
            : UserBox.Text.Length == 0 ? UserBox
            : PasswordBox.Password.Length == 0 ? PasswordBox : ConnectButton;
        target.Focus(FocusState.Programmatic);
    }

    private Button? FirstRecentCard() =>
        RecentList.ContainerFromIndex(0) is DependencyObject container && VisualTreeHelper.GetChildrenCount(container) > 0 &&
        VisualTreeHelper.GetChild(container, 0) is Grid { Children: [Button card, ..] } ? card : null;

    private void OnRecentLoaded(object sender, RoutedEventArgs e)
    {
        if (!focusFirstRecent || ((FrameworkElement)sender).DataContext is not SavedHost host || host != Recent.FirstOrDefault()) return;
        focusFirstRecent = false;
        ((Control)sender).Focus(FocusState.Programmatic);
    }

    /// <summary>Fills the form for a saved Mac, e.g. when its session asks the user to sign in again.</summary>
    public void Prefill(SavedHost host, bool focusPassword)
    {
        ShowSettings(false);
        Fill(host);
        if (focusPassword)
        {
            PasswordBox.Password = "";
            savedPasswordShown = false;
            PasswordBox.Focus(FocusState.Programmatic);
        }
    }

    private void ShowRecent()
    {
        var hosts = HostStore.Load();
        RecentList.ItemsSource = hosts;
        RecentSection.Visibility = hosts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Welcome.Visibility = hosts.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateFormHeader();
    }

    private void Fill(SavedHost host, bool editing = false)
    {
        filling = true;
        AddressBox.Text = host.Address;
        UserBox.Text = host.User;
        filling = false;
        string? saved = CredentialStore.Read(host);
        PasswordBox.Password = saved ?? "";
        savedPasswordShown = saved != null;
        RememberBox.IsChecked = saved != null;
        form = new(host, editing);
        UpdateFormHeader();
    }

    private void ClearForm()
    {
        filling = true;
        AddressBox.Text = UserBox.Text = "";
        filling = false;
        PasswordBox.Password = "";
        savedPasswordShown = false;
        RememberBox.IsChecked = true;
        form = default;
        UpdateFormHeader();
    }

    private void OnClearForm(object sender, RoutedEventArgs e)
    {
        ClearForm();
        AddressBox.Focus(FocusState.Programmatic);
    }

    // With no saved Macs the welcome text already introduces the form.
    private void UpdateFormHeader()
    {
        FormHeader.Text = form.Header;
        ClearFormButton.Visibility = form.Host is null ? Visibility.Collapsed : Visibility.Visible;
        FormHeaderRow.Visibility = form.Host is null && Recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // A saved password belongs to one account on one Mac; don't send it anywhere else.
    private void OnLoginChanged(object sender, TextChangedEventArgs e)
    {
        if (filling || !savedPasswordShown) return;
        PasswordBox.Password = "";
        savedPasswordShown = false;
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting) return;
        var host = (SavedHost)((FrameworkElement)sender).DataContext;
        if (((App)Application.Current).ActivateViewer(host)) return;
        Fill(host);
        if (PasswordBox.Password.Length > 0) OnConnect(sender, e);
        else PasswordBox.Focus(FocusState.Programmatic);
    }

    private void OnRecentMore(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        ((FrameworkElement)button.Parent).ContextFlyout.ShowAt(button);
    }

    // The menu opens from the card or its More button; both carry the card's Mac.
    private void OnRecentMenuOpening(object sender, object e) =>
        menuHost = (((FlyoutBase)sender).Target as FrameworkElement)?.DataContext as SavedHost;

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (menuHost is not { } host) return;
        Fill(host, editing: true);
        AddressBox.Focus(FocusState.Programmatic);
    }

    private async void OnForget(object sender, RoutedEventArgs e)
    {
        if (menuHost is not { } host) return;
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Forget {host.DisplayName}?",
            Content = $"This removes {host.Login} from Recent and deletes its saved password.",
            PrimaryButtonText = "Forget",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        HostStore.Forget(host);
        CredentialStore.Delete(host);
        if (form.Host?.Key == host.Key) ClearForm();
        ShowRecent();
    }

    private void OnFieldKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) OnConnect(sender, new RoutedEventArgs());
    }

    private void OnCancel(object sender, RoutedEventArgs e) => connection.CancelConnect();

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || connection.Stopping.IsCancellationRequested) return;
        HideError();
        if (!HostStore.TryParseAddress(AddressBox.Text, out string address, out int port))
        {
            ShowError(AddressBox.Text.Trim().Length == 0 ? "Enter your Mac's address, such as mac-mini.local or 192.168.1.20."
                : "Enter a valid address, such as mac-mini.local, 192.168.1.20, or mac-mini.local:5900.");
            AddressBox.Focus(FocusState.Programmatic);
            return;
        }
        string user = UserBox.Text.Trim(), password = PasswordBox.Password;
        if (user.Length == 0 || password.Length == 0)
        {
            ShowError(user.Length > 0 ? "Enter your password."
                : password.Length > 0 ? "Enter your Mac username." : "Enter your Mac username and password.");
            (user.Length == 0 ? (Control)UserBox : PasswordBox).Focus(FocusState.Programmatic);
            return;
        }

        var host = new SavedHost(address, port, user, DateTimeOffset.Now);
        if (((App)Application.Current).ActivateViewer(host)) return;
        var submitted = form.Submit(host, RememberBox.IsChecked == true);
        SetBusy(true, Recent.Find(h => h.Key == host.Key)?.DisplayName ?? host.Address);
        Control next = ConnectButton;
        try
        {
            var settings = SettingsStore.Load();
            bool match = settings.Resolution == DesktopResolution.MatchWindow;
            var placement = match ? ViewerPlacement.ForWindow(this) : (ViewerPlacement?)null;
            var desktop = settings.InitialSize(placement?.Desktop);
            var session = new RfbSession(settings.CreateConnectionOptions(host, desktop));
            await connection.ConnectAsync(session, ct => session.ConnectAsync(_ => ValueTask.FromResult<string?>(password), ct),
                accepted =>
                {
                    string name = accepted.DesktopName.Trim();
                    host = host with { Name = name.Length > 0 ? name : null };
                    HostStore.Remember(host);
                    if (submitted.RememberPassword) CredentialStore.Write(host, password);
                    else CredentialStore.Delete(host);
                    if (submitted.ReplacedHost is { } previous)
                    {
                        HostStore.Forget(previous);
                        // Windows generic credential target names are case-insensitive.
                        if (!StringComparer.OrdinalIgnoreCase.Equals(previous.Key, host.Key))
                            CredentialStore.Delete(previous);
                    }
                    ShowRecent();
                    ((App)Application.Current).OpenViewer(accepted, host, settings, desktop, placement);
                    // The hidden launcher keeps no typed password.
                    ClearForm();
                });
        }
        catch (Exception error)
        {
            if (!connection.Stopping.IsCancellationRequested) ShowError(Errors.Describe(error, host));
            if (error is AuthenticationException) next = PasswordBox;
        }
        finally
        {
            if (!connection.Stopping.IsCancellationRequested)
            {
                SetBusy(false);
                next.Focus(FocusState.Programmatic);
                if (next == PasswordBox) PasswordBox.SelectAll();
            }
        }
    }

    private void ShowError(string message)
    {
        Error.Message = message;
        Error.Visibility = Visibility.Visible;
        Error.IsOpen = true;
    }

    private void HideError() => Error.IsOpen = false;
    private void OnErrorClosed(InfoBar sender, InfoBarClosedEventArgs args) => Error.Visibility = Visibility.Collapsed;

    private void SetBusy(bool busy, string? name = null)
    {
        Busy.IsActive = busy;
        if (busy) ConnectingText.Text = $"Connecting to {name}…";
        Connecting.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled =
            ConnectButton.IsEnabled = ClearFormButton.IsEnabled = RecentList.IsEnabled = SettingsButton.IsEnabled = !busy;
        if (busy) CancelButton.Focus(FocusState.Programmatic);
    }
}
