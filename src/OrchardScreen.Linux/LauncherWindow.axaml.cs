using System.Reflection;
using System.Security.Authentication;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Media;
using OrchardScreen.Viewer.Sessions;

namespace OrchardScreen.Linux;

/// <summary>Saved Macs as one-click cards, Macs found on the network, a form for a new one,
/// and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling;
    private LauncherForm form;
    private NearbyMacBrowser? nearby;
    private readonly TailscaleMacFinder tailscale = new();
    private CancellationTokenSource? nearbyStop;
    private static readonly DesktopResolution[] Resolutions =
        [DesktopResolution.MatchWindow, DesktopResolution.FullHd, DesktopResolution.Retina2x, DesktopResolution.UltraHd, DesktopResolution.MacMainDisplay];

    public LauncherWindow()
    {
        InitializeComponent();
        VersionText.Text = $"OrchardScreen {typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";
        RememberBox.IsVisible = CredentialStore.IsAvailable;
        LoadSettings();
        ShowRecent();
        Opened += (_, _) => FocusFirstStep();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) StartNearby();
            else StopNearby();
        };
        Closed += async (_, _) =>
        {
            StopNearby();
            nearby?.Dispose();
            await connection.DisposeAsync();
        };
        StartNearby();
    }

    private List<SavedHost> Recent => RecentList.ItemsSource as List<SavedHost> ?? [];

    private void LoadSettings()
    {
        var settings = SettingsStore.Load();
        ResolutionBox.SelectedIndex = Math.Max(0, Array.IndexOf(Resolutions, settings.Resolution));
        DepthBox.SelectedIndex = settings.Depth == PixelDepth.Bits16 ? 1 : 0;
        VideoSwitch.IsChecked = settings.Video && VideoAvailable;
        VideoSwitch.IsEnabled = VideoAvailable;
        if (!VideoAvailable) VideoDescription.Text = "Needs the FFmpeg libraries that come with OrchardScreen; they weren't found next to the app.";
        VideoSwitch.IsCheckedChanged += (_, _) => Save(s => s with { Video = VideoSwitch.IsChecked == true });
        ResolutionBox.SelectionChanged += (_, _) =>
        {
            if (ResolutionBox.SelectedIndex >= 0) Save(s => s with { Resolution = Resolutions[ResolutionBox.SelectedIndex] });
        };
        DepthBox.SelectionChanged += (_, _) => Save(s => s with
        {
            Depth = DepthBox.SelectedIndex == 1 ? PixelDepth.Bits16 : PixelDepth.Bits32
        });
    }

    private static void Save(Func<Settings, Settings> change) => SettingsStore.Save(change(SettingsStore.Load()));

    /// <summary>HEVC video and audio need the bundled FFmpeg; without it the Mac is asked for screen updates only.</summary>
    private static bool VideoAvailable { get; } = LoadFFmpeg();

    private static bool LoadFFmpeg()
    {
        try
        {
            FFmpegLibrary.Initialize();
            return true;
        }
        catch (Exception error) when (error is DllNotFoundException or NotSupportedException or EntryPointNotFoundException) { return false; }
    }

    // Searching only while the launcher shows keeps a long session from querying the network for hours.
    private async void StartNearby()
    {
        if (nearbyStop is not null) return;
        try
        {
            if (nearby is null)
            {
                nearby = new NearbyMacBrowser();
                nearby.Changed += _ => Dispatcher.UIThread.Post(ShowNearby);
                tailscale.Changed += _ => Dispatcher.UIThread.Post(ShowNearby);
            }
            nearbyStop = new();
            await Task.WhenAll(nearby.RunAsync(nearbyStop.Token), tailscale.RunAsync(nearbyStop.Token));
        }
        // Without a usable network the launcher still works by address.
        catch (Exception error) when (error is System.Net.Sockets.SocketException or System.Net.NetworkInformation.NetworkInformationException) { }
    }

    private void StopNearby()
    {
        nearbyStop?.Cancel();
        nearbyStop?.Dispose();
        nearbyStop = null;
    }

    private void ShowNearby()
    {
        var macs = nearby is null ? new List<NearbyMac>() : new List<NearbyMac>(nearby.Macs);
        var tailnet = new List<NearbyMac>(TailscaleMacFinder.Without(tailscale.Macs, macs));
        NearbyList.ItemsSource = macs;
        NearbySection.IsVisible = macs.Count > 0;
        TailscaleList.ItemsSource = tailnet;
        TailscaleSection.IsVisible = tailnet.Count > 0;
    }

    private void OnShowSettings(object? sender, RoutedEventArgs e) => ShowSettings(true);
    private void OnBack(object? sender, RoutedEventArgs e) => ShowSettings(false);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SettingsPage.IsVisible)
        {
            e.Handled = true;
            ShowSettings(false);
        }
        else if (e.Key == Key.Escape && connection.IsConnecting)
        {
            e.Handled = true;
            connection.CancelConnect();
        }
        base.OnKeyDown(e);
    }

    private void ShowSettings(bool show)
    {
        HomePage.IsVisible = !show;
        SettingsPage.IsVisible = show;
        if (show)
        {
            HideError();
            ResolutionBox.Focus();
        }
        else FocusFirstStep();
    }

    public void ShowHome() => ShowSettings(false);

    /// <summary>Enter reconnects to the most recent Mac; without one, typing starts in the form.</summary>
    private void FocusFirstStep()
    {
        if (Recent.Count > 0 && RecentList.ContainerFromIndex(0) is { } first)
        {
            first.Focus();
            return;
        }
        Control target = string.IsNullOrEmpty(AddressBox.Text) ? AddressBox
            : string.IsNullOrEmpty(UserBox.Text) ? UserBox
            : string.IsNullOrEmpty(PasswordBox.Text) ? PasswordBox : ConnectButton;
        target.Focus();
    }

    /// <summary>Fills the form for a saved Mac, e.g. when its session asks the user to sign in again.</summary>
    public void Prefill(SavedHost host, bool focusPassword)
    {
        ShowSettings(false);
        Fill(host);
        if (focusPassword)
        {
            PasswordBox.Text = "";
            savedPasswordShown = false;
            PasswordBox.Focus();
        }
    }

    private void ShowRecent()
    {
        var hosts = HostStore.Load();
        RecentList.ItemsSource = hosts;
        RecentSection.IsVisible = hosts.Count > 0;
        Welcome.IsVisible = hosts.Count == 0;
        UpdateFormHeader();
    }

    private void Fill(SavedHost host, bool editing = false)
    {
        filling = true;
        AddressBox.Text = host.Address;
        UserBox.Text = host.User;
        filling = false;
        string? saved = CredentialStore.Read(host);
        PasswordBox.Text = saved ?? "";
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
        PasswordBox.Text = "";
        savedPasswordShown = false;
        RememberBox.IsChecked = true;
        form = default;
        UpdateFormHeader();
    }

    private void OnClearForm(object? sender, RoutedEventArgs e)
    {
        ClearForm();
        AddressBox.Focus();
    }

    // With no saved Macs the welcome text already introduces the form.
    private void UpdateFormHeader()
    {
        FormHeader.Text = form.Header;
        ClearFormButton.IsVisible = !form.IsEmpty;
        FormHeaderRow.IsVisible = !form.IsEmpty || Recent.Count > 0;
    }

    // A saved password belongs to one account on one Mac; don't send it anywhere else.
    private void OnLoginChanged(object? sender, TextChangedEventArgs e)
    {
        if (filling || !savedPasswordShown) return;
        PasswordBox.Text = "";
        savedPasswordShown = false;
    }

    private void OnRecentClick(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || (sender as Control)?.DataContext is not SavedHost host) return;
        Open(host);
    }

    private void Open(SavedHost host)
    {
        if (((App)Application.Current!).ActivateViewer(host)) return;
        Fill(host);
        if (!string.IsNullOrEmpty(PasswordBox.Text)) OnConnect(this, new RoutedEventArgs());
        else PasswordBox.Focus();
    }

    /// <summary>A Mac with a saved login connects like its Recent card; another one fills the form with its address.</summary>
    private void OnNearbyClick(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || (sender as Control)?.DataContext is not NearbyMac mac) return;
        if (HostStore.FindSaved(Recent, mac) is { } saved)
        {
            Open(saved);
            return;
        }
        ClearForm();
        filling = true;
        AddressBox.Text = mac.Address;
        filling = false;
        form = new(null, false, mac.Name);
        UpdateFormHeader();
        UserBox.Focus();
    }

    private void OnEdit(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SavedHost host) return;
        Fill(host, editing: true);
        AddressBox.Focus();
    }

    private async void OnForget(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SavedHost host) return;
        bool forget = await ConfirmDialog.Show(this, $"Forget {host.DisplayName}?",
            $"This removes {host.Login} from Recent and deletes its saved password.", "Forget");
        if (!forget) return;
        HostStore.Forget(host);
        CredentialStore.Delete(host);
        if (form.Host?.Key == host.Key) ClearForm();
        ShowRecent();
    }

    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnConnect(sender, new RoutedEventArgs());
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => connection.CancelConnect();

    private async void OnConnect(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || connection.Stopping.IsCancellationRequested) return;
        HideError();
        string addressText = AddressBox.Text ?? "";
        if (!HostStore.TryParseAddress(addressText, out string address, out int port))
        {
            ShowError(addressText.Trim().Length == 0 ? "Enter your Mac's address, such as mac-mini.local or 192.168.1.20."
                : "Enter a valid address, such as mac-mini.local, 192.168.1.20, or mac-mini.local:5900.");
            AddressBox.Focus();
            return;
        }
        string user = (UserBox.Text ?? "").Trim(), password = PasswordBox.Text ?? "";
        if (user.Length == 0 || password.Length == 0)
        {
            ShowError(user.Length > 0 ? "Enter your password."
                : password.Length > 0 ? "Enter your Mac username." : "Enter your Mac username and password.");
            (user.Length == 0 ? UserBox : PasswordBox).Focus();
            return;
        }

        var host = new SavedHost(address, port, user, DateTimeOffset.Now);
        if (((App)Application.Current!).ActivateViewer(host)) return;
        var submitted = form.Submit(host, RememberBox.IsVisible && RememberBox.IsChecked == true);
        SetBusy(true, Recent.Find(h => h.Key == host.Key)?.DisplayName ?? host.Address);
        Control next = ConnectButton;
        try
        {
            var stored = SettingsStore.Load();
            var settings = stored with { Video = stored.Video && VideoAvailable };
            var placement = settings.Resolution == DesktopResolution.MatchWindow ? ViewerPlacement.ForWindow(this) : null;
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
                        if (previous.Key != host.Key) CredentialStore.Delete(previous);
                    }
                    ShowRecent();
                    ((App)Application.Current!).OpenViewer(accepted, host, settings, desktop, placement);
                    Save(s => s.WithConnection(DateOnly.FromDateTime(DateTime.Now)));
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
                next.Focus();
                if (next == PasswordBox) PasswordBox.SelectAll();
            }
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBar.IsVisible = true;
    }

    private void HideError() => ErrorBar.IsVisible = false;
    private void OnErrorClose(object? sender, RoutedEventArgs e) => HideError();

    private void SetBusy(bool busy, string? name = null)
    {
        if (busy) ConnectingText.Text = $"Connecting to {name}…";
        Connecting.IsVisible = busy;
        AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled =
            ConnectButton.IsEnabled = ClearFormButton.IsEnabled = RecentList.IsEnabled = NearbyList.IsEnabled = TailscaleList.IsEnabled =
            SettingsButton.IsEnabled = !busy;
        if (busy) CancelButton.Focus();
    }
}
