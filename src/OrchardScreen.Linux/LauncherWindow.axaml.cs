using System.Reflection;
using System.Security.Authentication;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OrchardScreen.Client;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Media;
using OrchardScreen.Viewer.Sessions;

namespace OrchardScreen.Linux;

/// <summary>The Macs as picture cards or rows, with a side menu for Recent, Nearby and On Tailscale, a sign-in dialog
/// for a new or changed login, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling, picturesOn;
    // What the launcher itself last put in the form. Avalonia raises TextChanged after the change, so a field that
    // still holds this value wasn't edited by the user.
    private (string Address, string User, string Password) filled = ("", "", "");
    private int fills; // Each fill or clear of the form; a password read for an older one is dropped.
    private LauncherForm form;
    private LauncherPage page = LauncherPage.All;
    private List<SavedHost> saved = [];
    private IReadOnlyList<NearbyMac> nearby = [], tailnet = [];
    private readonly DiscoverySession discovery = new();
    private static readonly DesktopResolution[] Resolutions =
        [DesktopResolution.MatchWindow, DesktopResolution.FullHd, DesktopResolution.Retina2x, DesktopResolution.UltraHd, DesktopResolution.MacMainDisplay];

    /// <summary>The card's picture, read fresh so a picture saved by the last session shows.</summary>
    public static readonly FuncValueConverter<string?, Bitmap?> Picture = new(LoadPicture);
    public static readonly FuncValueConverter<SavedHost?, string> NoPictureText = new(host => host is null ? "Not signed in yet" : "No picture yet");
    public static readonly FuncValueConverter<MacCardKind, string> KindText = new(kind => kind switch
    {
        MacCardKind.Recent => "Recent",
        MacCardKind.Nearby => "Nearby",
        _ => "On Tailscale",
    });

    public LauncherWindow()
    {
        InitializeComponent();
        VersionText.Text = $"OrchardScreen {typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";
        RememberBox.IsVisible = CredentialStore.IsAvailable;
        LoadSettings();
        SideMenu.SelectedIndex = 0;
        Opened += (_, _) => FocusFirstStep();
        discovery.Changed += (macs, peers) => Dispatcher.UIThread.Post(() => ShowNearby(macs, peers));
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

    private static Bitmap? LoadPicture(string? path)
    {
        if (path is null) return null;
        try { return new Bitmap(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private void LoadSettings()
    {
        var settings = SettingsStore.Load();
        ResolutionBox.SelectedIndex = Math.Max(0, Array.IndexOf(Resolutions, settings.Resolution));
        DepthBox.SelectedIndex = settings.Depth == PixelDepth.Bits16 ? 1 : 0;
        VideoSwitch.IsChecked = settings.Video && VideoAvailable;
        VideoSwitch.IsEnabled = VideoAvailable;
        if (!VideoAvailable) VideoDescription.Text = "Needs the FFmpeg libraries that come with OrchardScreen; they weren't found next to the app.";
        PicturesSwitch.IsChecked = picturesOn = settings.SaveScreenPictures;
        ShowLayout(settings.Layout);
        PasswordBox.TextChanged += (_, _) => OnFormEdited();
        RememberBox.IsCheckedChanged += (_, _) => { if (!filling) fills++; };
        VideoSwitch.IsCheckedChanged += (_, _) => Save(s => s with { Video = VideoSwitch.IsChecked == true });
        PicturesSwitch.IsCheckedChanged += (_, _) => SavePictures(PicturesSwitch.IsChecked == true);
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

    private void SavePictures(bool on)
    {
        picturesOn = on;
        Save(s => s with { SaveScreenPictures = on });
        if (!on)
        {
            try { ScreenPictures.DeleteAll(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        ShowCards();
    }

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

    // Each round rebuilds the cards only when a Mac came or went, so a card under the pointer isn't replaced.
    private void ShowNearby(IReadOnlyList<NearbyMac> macs, IReadOnlyList<NearbyMac> peers)
    {
        if (macs.SequenceEqual(nearby) && peers.SequenceEqual(tailnet)) return;
        (nearby, tailnet) = (macs, peers);
        ShowCards();
    }

    private void ShowCards()
    {
        saved = HostStore.Load();
        string search = SearchBox.Text ?? "";
        var groups = MacCatalog.Groups(page, saved, nearby, tailnet, search, DateTimeOffset.Now,
            host => picturesOn ? ScreenPictures.Find(host) : null);
        GroupList.ItemsSource = groups;
        PageTitle.Text = MacCatalog.Title(page);
        EmptyText.Text = MacCatalog.Empty(page, search.Trim().Length > 0);
        EmptyText.IsVisible = groups.Count == 0;
        NearbyCount.Text = nearby.Count > 0 ? $"{nearby.Count}" : "";
        TailscaleCount.Text = tailnet.Count > 0 ? $"{tailnet.Count}" : "";
    }

    private void OnLayout(object? sender, RoutedEventArgs e)
    {
        var layout = ReferenceEquals(sender, ListButton) ? LauncherLayout.List : LauncherLayout.Gallery;
        Save(s => s with { Layout = layout });
        ShowLayout(layout);
    }

    private void ShowLayout(LauncherLayout layout)
    {
        GalleryButton.IsChecked = layout == LauncherLayout.Gallery;
        ListButton.IsChecked = layout == LauncherLayout.List;
        GroupList.ItemTemplate = (Avalonia.Controls.Templates.IDataTemplate)Resources[layout == LauncherLayout.List ? "ListGroup" : "GalleryGroup"]!;
    }

    private void OnSearch(object? sender, TextChangedEventArgs e) => ShowCards();

    private void OnNavigate(object? sender, SelectionChangedEventArgs e)
    {
        if (SideMenu.SelectedItem is not ListBoxItem { Tag: string tag }) return;
        page = Enum.Parse<LauncherPage>(tag);
        ShowSettings(false);
        ShowCards();
    }

    private void OnShowSettings(object? sender, RoutedEventArgs e)
    {
        SideMenu.SelectedItem = null;
        ShowSettings(true);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && LoginOverlay.IsVisible)
        {
            e.Handled = true;
            CloseDialog();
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
    }

    /// <summary>Back to the Macs, with pictures and logins saved since the launcher was hidden.</summary>
    public void ShowHome()
    {
        if (SettingsPage.IsVisible) SideMenu.SelectedIndex = 0;
        else ShowCards();
    }

    /// <summary>Enter reconnects to the most recent Mac.</summary>
    private void FocusFirstStep()
    {
        if (GroupList.ContainerFromIndex(0) is { } group &&
            group.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("card") || b.Classes.Contains("row")) is { } card)
            card.Focus();
    }

    /// <summary>Opens the sign-in dialog for a saved Mac, e.g. when its session asks the user to sign in again.</summary>
    public async void Prefill(SavedHost host, bool focusPassword)
    {
        ShowHome();
        ShowDialog(focusPassword ? PasswordBox : UserBox);
        await Fill(host, readPassword: !focusPassword);
        UpdateDialogTitle();
    }

    /// <summary>Fills the form for a saved Mac. The keyring may take a while, e.g. to ask for its own password,
    /// so the password arrives later; a newer fill or a cleared form wins.</summary>
    private async Task Fill(SavedHost host, bool editing = false, bool readPassword = true)
    {
        int generation = ++fills;
        SetFields(host.Address, host.User, "");
        savedPasswordShown = false;
        form = new(host, editing);
        string? stored = readPassword ? await CredentialStore.ReadAsync(host) : null;
        // The user edited the form meanwhile: the password belongs to what was there before.
        if (generation != fills) return;
        SetFields(host.Address, host.User, stored ?? "");
        filling = true;
        RememberBox.IsChecked = stored != null;
        filling = false;
        savedPasswordShown = stored != null;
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
    }

    private void ShowDialog(Control focus)
    {
        HideError();
        DialogErrorBar.IsVisible = false;
        UpdateDialogTitle();
        LoginOverlay.IsVisible = true;
        focus.Focus();
    }

    private void UpdateDialogTitle()
    {
        DialogTitle.Text = form.Header;
        DialogHint.IsVisible = form.IsEmpty;
    }

    // Cancel and Escape close the dialog and stop a connection it started.
    private void CloseDialog()
    {
        if (connection.IsConnecting) connection.CancelConnect();
        LoginOverlay.IsVisible = false;
        ClearForm();
    }

    private void OnDialogCancel(object? sender, RoutedEventArgs e) => CloseDialog();

    private void OnAddMac(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting) return;
        ClearForm();
        ShowDialog(AddressBox);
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

    private void OnCardClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is MacCard card) OpenCard(card);
    }

    private void OnMenuConnect(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is MacCard card) OpenCard(card);
    }

    private void OnCardMore(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Parent is Grid { Children: [Button card, ..] }) card.ContextFlyout?.ShowAt(card);
    }

    private void OpenCard(MacCard card)
    {
        if (connection.IsConnecting) return;
        if (card.Host is { } host)
        {
            Open(host);
            return;
        }
        if (card.Mac is not { } mac) return;
        var login = HostStore.SelectDiscoveryLogin(saved, mac);
        if (login.Open is { } match)
        {
            Open(match);
            return;
        }
        ClearForm();
        SetFields(mac.Address, login.PrefillUser ?? "", "");
        form = new(null, false, mac.Name);
        ShowDialog(login.PrefillUser is null ? UserBox : PasswordBox);
    }

    /// <summary>One click: a saved password connects at once; without one, the dialog asks for it.</summary>
    private async void Open(SavedHost host)
    {
        if (((App)Application.Current!).ActivateViewer(host)) return;
        int generation = fills + 1;
        await Fill(host);
        if (generation != fills) return;
        if (!string.IsNullOrEmpty(PasswordBox.Text)) OnConnect(this, new RoutedEventArgs());
        else ShowDialog(PasswordBox);
    }

    private async void OnEdit(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MacCard { Host: { } host } || connection.IsConnecting) return;
        ShowDialog(AddressBox);
        await Fill(host, editing: true);
        UpdateDialogTitle();
    }

    private async void OnForget(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MacCard { Host: { } host }) return;
        bool forget = await ConfirmDialog.Show(this, $"Forget {host.DisplayName}?",
            $"This removes {host.Login} from Recent and deletes its saved password and screen picture.", "Forget");
        if (!forget) return;
        HostStore.Forget(host);
        _ = CredentialStore.DeleteAsync(host);
        DeletePicture(host);
        if (form.Host?.Key == host.Key) ClearForm();
        ShowCards();
    }

    private static void DeletePicture(SavedHost host)
    {
        try { ScreenPictures.Delete(host); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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
        bool fromDialog = LoginOverlay.IsVisible;
        HideError();
        DialogErrorBar.IsVisible = false;
        string addressText = AddressBox.Text ?? "";
        if (!HostStore.TryParseAddress(addressText, out string address, out int port))
        {
            ShowDialogError(addressText.Trim().Length == 0 ? "Enter your Mac's address, such as mac-mini.local or 192.168.1.20."
                : "Enter a valid address, such as mac-mini.local, 192.168.1.20, or mac-mini.local:5900.");
            AddressBox.Focus();
            return;
        }
        string user = (UserBox.Text ?? "").Trim(), password = PasswordBox.Text ?? "";
        if (user.Length == 0 || password.Length == 0)
        {
            ShowDialogError(user.Length > 0 ? "Enter your password."
                : password.Length > 0 ? "Enter your Mac username." : "Enter your Mac username and password.");
            (user.Length == 0 ? UserBox : PasswordBox).Focus();
            return;
        }

        var host = new SavedHost(address, port, user, DateTimeOffset.Now);
        if (((App)Application.Current!).ActivateViewer(host))
        {
            LoginOverlay.IsVisible = false;
            return;
        }
        var submitted = form.Submit(host, RememberBox.IsVisible && RememberBox.IsChecked == true);
        SetBusy(true, fromDialog, saved.Find(h => h.Key == host.Key)?.DisplayName ?? host.Address);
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
                    if (submitted.ReplacedHost is { } previous)
                    {
                        HostStore.Forget(previous);
                        if (previous.Key != host.Key) DeletePicture(previous);
                    }
                    LoginOverlay.IsVisible = false;
                    ShowCards();
                    ((App)Application.Current!).OpenViewer(accepted, host, settings, desktop, placement);
                    Save(s => s.WithConnection(DateOnly.FromDateTime(DateTime.Now)));
                    // The hidden launcher keeps no typed password.
                    ClearForm();
                });
        }
        catch (Exception error)
        {
            if (!connection.Stopping.IsCancellationRequested) ShowFailure(error, host, fromDialog);
        }
        finally
        {
            if (!connection.Stopping.IsCancellationRequested) SetBusy(false, fromDialog);
        }
    }

    // A wrong saved password opens the dialog, so it can be typed again.
    private void ShowFailure(Exception error, SavedHost host, bool fromDialog)
    {
        string message = Errors.Describe(error, host);
        bool password = error is AuthenticationException;
        if (!fromDialog && !password)
        {
            ShowError(message);
            return;
        }
        if (!fromDialog)
        {
            filled = filled with { Password = "" };
            PasswordBox.Text = "";
            savedPasswordShown = false;
            ShowDialog(PasswordBox);
        }
        ShowDialogError(message);
        if (!password) return;
        PasswordBox.Focus();
        PasswordBox.SelectAll();
    }

    // In the background, in order: the keyring may ask to be unlocked. If it doesn't save, the Recent card asks for
    // the password next time.
    private static async Task SavePasswordAsync(SavedHost host, string? password, SavedHost? replaced)
    {
        if (password is not null) await CredentialStore.WriteAsync(host, password);
        else await CredentialStore.DeleteAsync(host);
        if (replaced is not null && replaced.Key != host.Key) await CredentialStore.DeleteAsync(replaced);
    }

    private void ShowDialogError(string message)
    {
        DialogErrorText.Text = message;
        DialogErrorBar.IsVisible = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBar.IsVisible = true;
    }

    private void HideError() => ErrorBar.IsVisible = false;
    private void OnErrorClose(object? sender, RoutedEventArgs e) => HideError();

    private void SetBusy(bool busy, bool fromDialog, string? name = null)
    {
        AddButton.IsEnabled = SettingsButton.IsEnabled = !busy;
        if (fromDialog)
        {
            if (busy) DialogBusyText.Text = $"Connecting to {name}…";
            DialogBusy.IsVisible = busy;
            AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled = ConnectButton.IsEnabled = !busy;
            return;
        }
        if (busy) ConnectingText.Text = $"Connecting to {name}…";
        Connecting.IsVisible = busy;
        if (busy) CancelButton.Focus();
    }
}
