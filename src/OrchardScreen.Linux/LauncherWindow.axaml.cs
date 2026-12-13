using System.Reflection;
using System.Security.Authentication;
using Avalonia;
using Avalonia.Automation;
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

/// <summary>The Macs as cards or rows, a sign-in dialog, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling, picturesOn;
    private bool opening; // A card waits for the keyring before it connects.
    // What the launcher itself last put in the form. Avalonia raises TextChanged after the change, so a field that
    // still holds this value wasn't edited by the user.
    private (string Address, string User, string Password) filled = ("", "", "");
    private int fills; // Each fill or clear of the form; a password read for an older one is dropped.
    private LauncherForm form;
    private LauncherPage page = LauncherPage.All;
    private List<SavedHost> saved = [];
    private IReadOnlyList<NearbyMac> nearby = [], tailnet = [];
    private readonly DiscoverySession discovery = new();
    private int lastPage;
    // The card to focus once it's laid out: the most recent Mac at launch, so Enter reconnects, or the focused card
    // after the cards were rebuilt.
    private string? focusCardId;
    private bool focusFirstCard = true;
    private static readonly DesktopResolution[] Resolutions =
        [DesktopResolution.MatchWindow, DesktopResolution.FullHd, DesktopResolution.Retina2x, DesktopResolution.UltraHd, DesktopResolution.MacMainDisplay];

    public static readonly FuncValueConverter<string?, Bitmap?> Picture = new(LoadPicture);

    public LauncherWindow()
    {
        InitializeComponent();
        VersionText.Text = $"OrchardScreen {typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";
        RememberBox.IsVisible = CredentialStore.IsAvailable;
        LoadSettings();
        saved = HostStore.Load();
        SideMenu.SelectedIndex = 0;
        Opened += (_, _) =>
        {
            if (!saved.Any()) AddButton.Focus();
        };
        SizeChanged += (_, e) => FitWidth(e.NewSize.Width);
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
        if (!VideoAvailable) VideoDescription.Text = "The FFmpeg libraries bundled with OrchardScreen weren't found next to the app.";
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
        try { ScreenPictures.SetEnabled(on); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError($"Couldn't delete the screen pictures. {error.Message}");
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

    // Each round rebuilds the cards only when a Mac came, went or moved, so a card under the pointer isn't replaced.
    private void ShowNearby(IReadOnlyList<NearbyMac> macs, IReadOnlyList<NearbyMac> peers)
    {
        if (MacCatalog.SameMacs(macs, nearby) && MacCatalog.SameMacs(peers, tailnet)) return;
        (nearby, tailnet) = (macs, peers);
        ShowCards();
    }

    private void ShowCards()
    {
        string search = SearchBox.Text ?? "";
        var groups = MacCatalog.Groups(page, saved, nearby, tailnet, search, DateTimeOffset.Now,
            host => picturesOn ? ScreenPictures.Find(host) : null);
        if (FocusManager?.GetFocusedElement() is Control { DataContext: MacCard focused } control && GroupList.IsVisualAncestorOf(control))
            focusCardId = focused.Id;
        if (focusFirstCard)
        {
            focusFirstCard = false;
            focusCardId = groups.SelectMany(g => g.Cards).FirstOrDefault(c => c.Host is not null)?.Id;
            if (focusCardId is null) AddButton.Focus();
        }
        GroupList.ItemsSource = groups;
        PageTitle.Text = MacCatalog.Title(page);
        EmptyText.Text = MacCatalog.Empty(page, search.Trim().Length > 0);
        EmptyText.IsVisible = groups.Count == 0;
        NearbyCount.Text = nearby.Count > 0 ? $"{nearby.Count}" : "";
        TailscaleCount.Text = tailnet.Count > 0 ? $"{tailnet.Count}" : "";
    }

    private void OnCardLoaded(object? sender, RoutedEventArgs e)
    {
        if (focusCardId is null || sender is not Control { DataContext: MacCard card } control || card.Id != focusCardId) return;
        focusCardId = null;
        control.Focus();
    }

    // A narrow window keeps the side menu's icons and the Add a Mac icon, so the title and search still fit.
    private void FitWidth(double width)
    {
        bool narrow = width < 800;
        Root.ColumnDefinitions[0].Width = new GridLength(narrow ? 64 : 220);
        SidePane.Classes.Set("compact", narrow);
        // Tooltips name what only shows as an icon.
        foreach (var item in SideMenu.Items.OfType<ListBoxItem>())
            ToolTip.SetTip(item, narrow ? AutomationProperties.GetName(item) : null);
        ToolTip.SetTip(SettingsButton, narrow ? "Settings" : null);
        AddText.IsVisible = !narrow;
        ToolTip.SetTip(AddButton, narrow ? "Add a Mac" : null);
        SearchBox.Width = narrow ? 160 : 200;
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
        lastPage = SideMenu.SelectedIndex;
        page = Enum.Parse<LauncherPage>(tag);
        CancelOpening();
        focusFirstCard |= SettingsPage.IsVisible;
        ShowSettings(false);
        ShowCards();
    }

    private void OnShowSettings(object? sender, RoutedEventArgs e)
    {
        SideMenu.SelectedItem = null;
        CancelOpening();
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
        else if (e.Key == Key.Escape && opening)
        {
            e.Handled = true;
            CancelOpening();
        }
        else if (e.Key == Key.Escape && SettingsPage.IsVisible)
        {
            e.Handled = true;
            SideMenu.SelectedIndex = lastPage;
        }
        base.OnKeyDown(e);
    }

    private void ShowSettings(bool show)
    {
        HomePage.IsVisible = !show;
        SettingsPage.IsVisible = show;
        SettingsButton.Classes.Set("selected", show);
        if (show)
        {
            HideError();
            ResolutionBox.Focus();
        }
    }

    /// <summary>Back to the Macs, with the logins and pictures saved while the launcher was hidden.</summary>
    public void ShowHome()
    {
        saved = HostStore.Load();
        focusFirstCard = true;
        if (SettingsPage.IsVisible) SideMenu.SelectedIndex = lastPage;
        else ShowCards();
    }

    private bool Busy => connection.IsConnecting || opening;

    /// <summary>Opens the sign-in dialog for a saved Mac, e.g. when its session asks the user to sign in again.
    /// A connection or dialog already in the launcher goes first; the launcher only comes to the front.</summary>
    public async void Prefill(SavedHost host, bool focusPassword)
    {
        ShowHome();
        if (Busy || LoginOverlay.IsVisible) return;
        // Fill sets the fields and title before it waits for the keyring.
        var fill = Fill(host, readPassword: !focusPassword);
        ShowDialog(focusPassword ? PasswordBox : UserBox);
        await fill;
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
        SetDialogVisible(true);
        focus.Focus();
    }

    // While it's open the launcher behind it takes no input, so Tab stays in the dialog.
    private void SetDialogVisible(bool visible)
    {
        LoginOverlay.IsVisible = visible;
        SidePane.IsEnabled = MainPane.IsEnabled = !visible;
    }

    private void UpdateDialogTitle()
    {
        DialogTitle.Text = form.Header;
        DialogHint.IsVisible = form.IsEmpty;
    }

    // While it connects, Cancel and Escape stop the connection and keep what was typed, e.g. to fix a mistyped address.
    private void CloseDialog()
    {
        if (connection.IsConnecting)
        {
            connection.CancelConnect();
            return;
        }
        SetDialogVisible(false);
        ClearForm();
    }

    private void OnDialogCancel(object? sender, RoutedEventArgs e) => CloseDialog();

    private void OnAddMac(object? sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting) return;
        CancelOpening();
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
        if (sender is Control more && more.Parent is Grid { Children: [Button card, ..] }) card.ContextFlyout?.ShowAt(more);
    }

    private void OpenCard(MacCard card)
    {
        if (Busy) return;
        if (card.Host is { } host)
        {
            Open(host);
            return;
        }
        if (card.Mac is not { } mac) return;
        ClearForm();
        SetFields(mac.Address, card.PrefillUser ?? "", "");
        form = new(null, false, mac.Name);
        ShowDialog(card.PrefillUser is null ? UserBox : PasswordBox);
    }

    private async void Open(SavedHost host)
    {
        if (((App)Application.Current!).ActivateViewer(host)) return;
        int generation = fills + 1;
        // While the keyring answers, Forget or another Mac can't start. Only CancelOpening clears the form meanwhile.
        SetOpening(true);
        try { await Fill(host); }
        finally
        {
            if (generation == fills) SetOpening(false);
        }
        if (generation != fills) return;
        if (!string.IsNullOrEmpty(PasswordBox.Text)) OnConnect(this, new RoutedEventArgs());
        else ShowDialog(PasswordBox);
    }

    // The keyring may wait to be unlocked; Escape or another page drops the Mac it was opening.
    private void CancelOpening()
    {
        if (!opening) return;
        ClearForm();
        SetOpening(false);
    }

    private void SetOpening(bool value)
    {
        opening = value;
        CardScroller.IsEnabled = !value;
    }

    private async void OnEdit(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MacCard { Host: { } host } || Busy) return;
        var fill = Fill(host, editing: true);
        ShowDialog(AddressBox);
        await fill;
    }

    private async void OnForget(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MacCard { Host: { } host } || Busy) return;
        bool forget = await ConfirmDialog.Show(this, $"Forget {host.DisplayName}?",
            $"Removes {host.Login}, its saved password and its screen picture.", "Forget");
        if (!forget || Busy) return;
        HostStore.Forget(host);
        _ = CredentialStore.DeleteAsync(host);
        DeletePicture(host);
        if (form.Host?.Key == host.Key) ClearForm();
        saved = HostStore.Load();
        ShowCards();
    }

    private void DeletePicture(SavedHost host)
    {
        try { ScreenPictures.Delete(host); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError($"Couldn't delete the screen picture of {host.DisplayName}. {error.Message}");
        }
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
            SetDialogVisible(false);
            return;
        }
        var submitted = form.Submit(host, RememberBox.IsVisible && RememberBox.IsChecked == true);
        SetBusy(true, fromDialog, saved.Find(h => h.Key == host.Key)?.DisplayName ?? host.Address);
        Exception? failure = null;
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
                    SavePassword(host, submitted.RememberPassword ? password : null, submitted.ReplacedHost);
                    if (submitted.ReplacedHost is { } previous)
                    {
                        HostStore.Forget(previous);
                        if (previous.Key != host.Key) DeletePicture(previous);
                    }
                    saved = HostStore.Load();
                    ShowCards();
                    ((App)Application.Current!).OpenViewer(accepted, host, settings, desktop, placement);
                    // Only once the viewer is open: if it can't start, the dialog shows why.
                    SetDialogVisible(false);
                    Save(s => s.WithConnection(DateOnly.FromDateTime(DateTime.Now)));
                    // The hidden launcher keeps no typed password.
                    ClearForm();
                });
        }
        catch (Exception error) { failure = error; }
        if (connection.Stopping.IsCancellationRequested) return;
        // The fields are enabled again before the error focuses the password.
        SetBusy(false, fromDialog);
        if (failure is not null) ShowFailure(failure, host);
    }

    // A wrong saved password opens the dialog, so it can be typed again. The error shows where the user is looking.
    private void ShowFailure(Exception error, SavedHost host)
    {
        string message = Errors.Describe(error, host);
        bool password = error is AuthenticationException;
        if (!LoginOverlay.IsVisible && !password)
        {
            ShowError(message);
            return;
        }
        if (!LoginOverlay.IsVisible)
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

    // In the background: the keyring may ask to be unlocked. Both changes are queued now, so they run in this order
    // before any later one and quitting waits for both. If it doesn't save, the Recent card asks for the password
    // next time.
    private static void SavePassword(SavedHost host, string? password, SavedHost? replaced)
    {
        _ = password is not null ? CredentialStore.WriteAsync(host, password) : CredentialStore.DeleteAsync(host);
        if (replaced is not null && replaced.Key != host.Key) _ = CredentialStore.DeleteAsync(replaced);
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
        // No other Mac, Edit or Forget while one connects.
        AddButton.IsEnabled = SettingsButton.IsEnabled = CardScroller.IsEnabled = !busy;
        if (fromDialog)
        {
            DialogBusyText.Text = "Connecting…";
            DialogBusy.IsVisible = busy;
            AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled = ConnectButton.IsEnabled = !busy;
            return;
        }
        if (busy) ConnectingText.Text = $"Connecting to {name}…";
        Connecting.IsVisible = busy;
        if (busy) CancelButton.Focus();
    }
}
