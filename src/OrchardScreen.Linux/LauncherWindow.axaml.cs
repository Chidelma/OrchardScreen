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
    // What the launcher itself last put in the form. Avalonia raises TextChanged after the change, so a field that
    // still holds this value wasn't edited by the user.
    private (string Address, string User, string Password) filled = ("", "", "");
    private int fills; // Each fill or clear of the form; a password read for an older one is dropped.
    private LauncherForm form;
    private readonly DiscoverySession discovery = new();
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
        discovery.Changed += (macs, tailnet) => Dispatcher.UIThread.Post(() => ShowNearby(macs, tailnet));
        PropertyChanged += async (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) discovery.Start();
            else await discovery.StopAsync();
        };
        if (IsVisible) discovery.Start();
        Closed += async (_, _) =>
        {
            await Task.WhenAll(discovery.StopAsync(), connection.DisposeAsync().AsTask());
        };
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
        PasswordBox.TextChanged += (_, _) => OnFormEdited();
        RememberBox.IsCheckedChanged += (_, _) => { if (!filling) fills++; };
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

    private void ShowNearby(IReadOnlyList<NearbyMac> macs, IReadOnlyList<NearbyMac> tailnet)
    {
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
    public async void Prefill(SavedHost host, bool focusPassword)
    {
        ShowSettings(false);
        if (focusPassword)
        {
            await Fill(host, readPassword: false);
            PasswordBox.Focus();
        }
        else await Fill(host);
    }

    private void ShowRecent()
    {
        var hosts = HostStore.Load();
        RecentList.ItemsSource = hosts;
        RecentSection.IsVisible = hosts.Count > 0;
        Welcome.IsVisible = hosts.Count == 0;
        UpdateFormHeader();
    }

    /// <summary>Fills the form for a saved Mac. The keyring may take a while, e.g. to ask for its own password,
    /// so the password arrives later; a newer fill or a cleared form wins.</summary>
    private async Task Fill(SavedHost host, bool editing = false, bool readPassword = true)
    {
        int generation = ++fills;
        SetFields(host.Address, host.User, "");
        savedPasswordShown = false;
        form = new(host, editing);
        UpdateFormHeader();
        string? saved = readPassword ? await CredentialStore.ReadAsync(host) : null;
        // The user edited the form meanwhile: the password belongs to what was there before.
        if (generation != fills) return;
        SetFields(host.Address, host.User, saved ?? "");
        filling = true;
        RememberBox.IsChecked = saved != null;
        filling = false;
        savedPasswordShown = saved != null;
    }

    private void SetFields(string address, string user, string password)
    {
        filled = (address, user, password);
        AddressBox.Text = address;
        UserBox.Text = user;
        PasswordBox.Text = password;
    }

    private bool Edited => (AddressBox.Text ?? "", UserBox.Text ?? "", PasswordBox.Text ?? "") != filled;

    private void ClearForm()
    {
        fills++;
        SetFields("", "", "");
        filling = true;
        RememberBox.IsChecked = true;
        filling = false;
        savedPasswordShown = false;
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
        if (!Edited) return;
        // A password still coming from the keyring belongs to what was there before.
        fills++;
        if (!savedPasswordShown) return;
        filled = filled with { Password = "" };
        PasswordBox.Text = "";
        savedPasswordShown = false;
    }

    private void OnFormEdited()
    {
        if (Edited) fills++;
    }

    private void OnRecentClick(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || (sender as Control)?.DataContext is not SavedHost host) return;
        Open(host);
    }

    private async void Open(SavedHost host)
    {
        if (((App)Application.Current!).ActivateViewer(host)) return;
        int generation = fills + 1;
        await Fill(host);
        if (generation != fills) return;
        if (!string.IsNullOrEmpty(PasswordBox.Text)) OnConnect(this, new RoutedEventArgs());
        else PasswordBox.Focus();
    }

    private void OnNearbyClick(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting || (sender as Control)?.DataContext is not NearbyMac mac) return;
        var login = HostStore.SelectDiscoveryLogin(Recent, mac);
        if (login.Open is { } saved)
        {
            Open(saved);
            return;
        }
        ClearForm();
        SetFields(mac.Address, login.PrefillUser ?? "", "");
        form = new(null, false, mac.Name);
        UpdateFormHeader();
        if (login.PrefillUser is not null) PasswordBox.Focus();
        else UserBox.Focus();
    }

    private async void OnEdit(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SavedHost host) return;
        AddressBox.Focus();
        await Fill(host, editing: true);
    }

    private async void OnForget(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SavedHost host) return;
        bool forget = await ConfirmDialog.Show(this, $"Forget {host.DisplayName}?",
            $"This removes {host.Login} from Recent and deletes its saved password.", "Forget");
        if (!forget) return;
        HostStore.Forget(host);
        _ = CredentialStore.DeleteAsync(host);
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
                    _ = SavePasswordAsync(host, submitted.RememberPassword ? password : null, submitted.ReplacedHost);
                    if (submitted.ReplacedHost is { } previous) HostStore.Forget(previous);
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

    // In the background, in order: the keyring may ask to be unlocked. If it doesn't save, the Recent card asks for
    // the password next time.
    private static async Task SavePasswordAsync(SavedHost host, string? password, SavedHost? replaced)
    {
        if (password is not null) await CredentialStore.WriteAsync(host, password);
        else await CredentialStore.DeleteAsync(host);
        if (replaced is not null && replaced.Key != host.Key) await CredentialStore.DeleteAsync(replaced);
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
