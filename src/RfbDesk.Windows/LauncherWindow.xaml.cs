using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml;
using RfbDesk.Client;
using RfbDesk.Viewer.Sessions;
using Windows.System;

namespace RfbDesk.Windows;

public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling;

    public LauncherWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Resize(new(480, 780));
        var settings = SettingsStore.Load();
        ResolutionBox.SelectedIndex = settings.Resolution == DesktopResolution.UltraHd ? 1 : 0;
        ResolutionBox.SelectionChanged += (_, _) => SettingsStore.Save(SettingsStore.Load() with
        {
            Resolution = ResolutionBox.SelectedIndex == 1 ? DesktopResolution.UltraHd : DesktopResolution.FullHd
        });
        VideoBox.IsChecked = settings.Video;
        VideoBox.Click += (_, _) => SettingsStore.Save(SettingsStore.Load() with { Video = VideoBox.IsChecked == true });
        QualityChoice.SelectedIndex = settings.Depth == PixelDepth.Bits16 ? 1 : 0;
        QualityChoice.SelectionChanged += (_, _) => SettingsStore.Save(SettingsStore.Load() with { Depth = Depth });
        MetricsBox.IsChecked = settings.SessionMetrics;
        MetricsBox.Click += (_, _) => SettingsStore.Save(SettingsStore.Load() with { SessionMetrics = MetricsBox.IsChecked == true });
        ShowRecent();
        var last = (RecentList.ItemsSource as List<SavedHost>)?.FirstOrDefault();
        if (last != null) Fill(last);
        Activated += FocusFirstStep;
        Closed += async (_, _) => await connection.DisposeAsync();
    }

    private PixelDepth Depth => QualityChoice.SelectedIndex == 1 ? PixelDepth.Bits16 : PixelDepth.Bits32;

    private void FocusFirstStep(object sender, WindowActivatedEventArgs e)
    {
        Activated -= FocusFirstStep;
        Control target = AddressBox.Text.Length == 0 ? AddressBox
            : UserBox.Text.Length == 0 ? UserBox
            : PasswordBox.Password.Length == 0 ? PasswordBox : ConnectButton;
        target.Focus(FocusState.Programmatic);
    }

    /// <summary>Fills the form for a saved Mac, e.g. when its session asks the user to sign in again.</summary>
    public void Prefill(SavedHost host, bool focusPassword)
    {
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
        RecentHeader.Visibility = RecentList.Visibility = hosts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Fill(SavedHost host)
    {
        filling = true;
        AddressBox.Text = host.Address;
        UserBox.Text = host.User;
        filling = false;
        string? saved = CredentialStore.Read(host);
        PasswordBox.Password = saved ?? "";
        savedPasswordShown = saved != null;
        RememberBox.IsChecked = saved != null || RememberBox.IsChecked == true;
    }

    // A saved password belongs to one account on one Mac; don't send it anywhere else.
    private void OnLoginChanged(object sender, TextChangedEventArgs e)
    {
        if (filling || !savedPasswordShown) return;
        PasswordBox.Password = "";
        savedPasswordShown = false;
    }

    private void OnRecentClick(object sender, ItemClickEventArgs e)
    {
        if (connection.IsConnecting) return;
        Fill((SavedHost)e.ClickedItem);
        if (PasswordBox.Password.Length > 0) OnConnect(sender, new RoutedEventArgs());
        else PasswordBox.Focus(FocusState.Programmatic);
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        Fill((SavedHost)((FrameworkElement)sender).DataContext);
        AddressBox.Focus(FocusState.Programmatic);
    }

    private void OnForget(object sender, RoutedEventArgs e)
    {
        var host = (SavedHost)((FrameworkElement)sender).DataContext;
        HostStore.Forget(host);
        CredentialStore.Delete(host);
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
            ShowError("Enter a valid address, such as 192.168.1.20, mac-mini, or mac-mini:5900.");
            return;
        }
        string user = UserBox.Text.Trim(), password = PasswordBox.Password;
        if (user.Length == 0 || password.Length == 0)
        {
            ShowError(user.Length == 0 ? "Enter your Mac username and password." : "Enter your password.");
            return;
        }

        var host = new SavedHost(address, port, user, DateTimeOffset.Now);
        if (((App)Application.Current).ActivateViewer(host)) return;
        SetBusy(true);
        try
        {
            var session = new RfbSession(SettingsStore.Load().CreateConnectionOptions(host));
            await connection.ConnectAsync(session, ct => session.ConnectAsync(_ => ValueTask.FromResult<string?>(password), ct),
                accepted =>
                {
                    string name = accepted.DesktopName.Trim();
                    host = host with { Name = name.Length > 0 ? name : null };
                    HostStore.Remember(host);
                    if (RememberBox.IsChecked == true) CredentialStore.Write(host, password);
                    else CredentialStore.Delete(host);
                    ShowRecent();
                    ((App)Application.Current).OpenViewer(accepted, host);
                });
        }
        catch (Exception error)
        {
            if (!connection.Stopping.IsCancellationRequested) ShowError(Errors.Describe(error, host));
        }
        finally
        {
            if (!connection.Stopping.IsCancellationRequested) SetBusy(false);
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

    private void SetBusy(bool busy)
    {
        Busy.IsActive = busy;
        ResolutionBox.IsEnabled = !busy;
        AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled = RecentList.IsEnabled = !busy;
        ConnectButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) CancelButton.Focus(FocusState.Programmatic);
    }
}
