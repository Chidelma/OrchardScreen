using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml;
using OrchardScreen.Client;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Localization;
using OrchardScreen.Viewer.Resources;
using OrchardScreen.Viewer.Sessions;
using Windows.ApplicationModel.DataTransfer;

namespace OrchardScreen.Windows;

/// <summary>The Macs as cards or rows, a sign-in dialog, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, dialogOpen, dialogConnecting, picturesOn;
    // What the launcher itself last put in the address and user fields. WinUI raises TextChanged after the change,
    // so a field that still holds this value wasn't edited by the user.
    private (string Address, string User) filled = ("", "");
    private MacCard? menuCard;
    private LauncherForm form;
    private LauncherPage page = LauncherPage.All;
    private List<SavedHost> saved = [];
    private List<NearbyMac> nearby = [], tailnet = [];
    // The cards shown, by Id. A card element carries only its Id: a managed object set as XAML data doesn't come back
    // from DataContext under NativeAOT.
    private readonly Dictionary<string, MacCard> cards = [];
    private Control? dialogFocus;
    private ContentDialog? confirm; // The Forget question; WinUI shows one ContentDialog at a time.
    private NavigationViewItem? lastPage;
    // The card to focus once it's laid out: the most recent Mac at launch, so Enter reconnects, or the focused card
    // after the cards were rebuilt.
    private string? focusCardId;
    private bool focusFirstCard = true;
    private readonly DiscoverySession discovery = new();

    public LauncherWindow()
    {
        InitializeComponent();
        ((FrameworkElement)Content).Language = InterfaceText.Tag;
        NativeWindow.SetAppIcon(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            double scale = NativeWindow.Scale(this);
            presenter.PreferredMinimumWidth = (int)(520 * scale);
            presenter.PreferredMinimumHeight = (int)(440 * scale);
        }
        PlaceAtCentre(width: 1000, height: 680);
        SizeChanged += (_, e) => FitWidth(e.Size.Width);
        LoadSettings();
        saved = HostStore.Load();
        Nav.SelectedItem = AllItem;
        ShowStarPrompt();
        Activated += FocusAddWithoutSavedMacs;
        LoginDialog.Opened += (_, _) => dialogFocus?.Focus(FocusState.Programmatic);
        discovery.Changed += (macs, tailnet) => DispatcherQueue.TryEnqueue(() => ShowNearby(macs, tailnet));
        AppWindow.Changed += async (_, args) =>
        {
            if (!args.DidVisibilityChange) return;
            if (AppWindow.IsVisible) discovery.Start();
            else await discovery.StopAsync();
        };
        if (AppWindow.IsVisible) discovery.Start();
        Closed += async (_, _) =>
        {
            await Task.WhenAll(discovery.StopAsync(), connection.DisposeAsync().AsTask());
        };
    }

    // Each round rebuilds the cards only when a Mac came, went or moved, so a card under the pointer isn't replaced.
    private void ShowNearby(IReadOnlyList<NearbyMac> macs, IReadOnlyList<NearbyMac> peers)
    {
        if (MacCatalog.SameMacs(macs, nearby) && MacCatalog.SameMacs(peers, tailnet)) return;
        (nearby, tailnet) = ([.. macs], [.. peers]);
        ShowCards();
    }

    // A concrete List lets CsWinRT generate the list's WinRT wrapper at build time. Under NativeAOT an interface such
    // as IReadOnlyList<T> has none, and the first card would end the app with CLASS_E_CLASSNOTAVAILABLE.
    private void ShowCards()
    {
        bool searching = SearchBox.Text.Trim().Length > 0;
        List<MacGroup> groups = MacCatalog.Groups(page, saved, nearby, tailnet, SearchBox.Text, DateTimeOffset.Now,
            host => picturesOn ? ScreenPictures.Find(host) : null);
        if (Content.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is FrameworkElement { Tag: string id } &&
            cards.ContainsKey(id)) focusCardId = id;
        if (focusFirstCard)
        {
            focusFirstCard = false;
            focusCardId = groups.SelectMany(g => g.Cards).FirstOrDefault(c => c.Host is not null)?.Id;
            if (focusCardId is null) AddButton.Focus(FocusState.Programmatic);
        }
        cards.Clear();
        foreach (var card in groups.SelectMany(g => g.Cards)) cards[card.Id] = card;
        GroupList.ItemsSource = groups;
        PageTitle.Text = MacCatalog.Title(page);
        EmptyText.Text = MacCatalog.Empty(page, searching);
        EmptyText.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowCount(NearbyBadge, nearby.Count);
        ShowCount(TailscaleBadge, tailnet.Count);
    }

    private static void ShowCount(InfoBadge badge, int count)
    {
        badge.Value = count;
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The card's picture, read fresh so a picture saved by the last session shows.</summary>
    public static ImageSource? Picture(string? path) => path is null ? null
        : new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache, UriSource = new Uri(path) };

    public static Visibility Shown(string text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    // A narrow window keeps the Add a Mac icon and a shorter search box, so the page title still fits.
    private void FitWidth(double width)
    {
        bool narrow = width < 760;
        SearchBox.Width = narrow ? 160 : 220;
        AddText.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(AddButton, narrow ? Strings.LauncherAdd : null);
    }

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
        LanguageBox.ItemsSource = AppLanguage.Choices.Select(AppLanguage.Label).ToList();
        LanguageBox.SelectedIndex = Math.Max(0, Array.IndexOf(AppLanguage.Choices, settings.Language));
        var resolutions = LauncherText.Resolutions;
        ResolutionBox.ItemsSource = resolutions.Select(r => r.Label).ToList();
        ResolutionBox.SelectedIndex = Math.Max(0, Array.FindIndex(resolutions, r => r.Resolution == settings.Resolution));
        VideoSwitch.IsOn = settings.Video;
        DepthBox.SelectedIndex = settings.Depth == PixelDepth.Bits16 ? 1 : 0;
        MetricsSwitch.IsOn = settings.SaveMetrics;
        PicturesSwitch.IsOn = picturesOn = settings.SaveScreenPictures;
        ShowLayout(settings.Layout);
        LanguageBox.SelectionChanged += (_, _) =>
        {
            if (LanguageBox.SelectedIndex >= 0) Save(s => s with { Language = AppLanguage.Choices[LanguageBox.SelectedIndex] });
        };
        ResolutionBox.SelectionChanged += (_, _) =>
        {
            if (ResolutionBox.SelectedIndex >= 0) Save(s => s with { Resolution = resolutions[ResolutionBox.SelectedIndex].Resolution });
        };
        VideoSwitch.Toggled += (_, _) => Save(s => s with { Video = VideoSwitch.IsOn });
        DepthBox.SelectionChanged += (_, _) => Save(s => s with
        {
            Depth = DepthBox.SelectedIndex == 1 ? PixelDepth.Bits16 : PixelDepth.Bits32
        });
        MetricsSwitch.Toggled += (_, _) => Save(s => s with { SaveMetrics = MetricsSwitch.IsOn });
        PicturesSwitch.Toggled += (_, _) => SavePictures(PicturesSwitch.IsOn);
    }

    private void SavePictures(bool on)
    {
        picturesOn = on;
        Save(s => s with { SaveScreenPictures = on });
        try { ScreenPictures.SetEnabled(on); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError(LauncherText.DeletePicturesError(error));
        }
        ShowCards();
    }

    private static void Save(Func<Settings, Settings> change) => SettingsStore.Save(change(SettingsStore.Load()));

    private void OnLayout(object sender, RoutedEventArgs e)
    {
        var layout = ReferenceEquals(sender, ListButton) ? LauncherLayout.List : LauncherLayout.Gallery;
        Save(s => s with { Layout = layout });
        ShowLayout(layout);
        ShowCards();
    }

    private void ShowLayout(LauncherLayout layout)
    {
        GalleryButton.IsChecked = layout == LauncherLayout.Gallery;
        ListButton.IsChecked = layout == LauncherLayout.List;
        GroupList.ItemTemplate = (DataTemplate)((Grid)Content).Resources[layout == LauncherLayout.List ? "ListGroup" : "GalleryGroup"];
    }

    private void OnSearch(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ShowCards();

    private void OnPaneToggle(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    private void OnNavigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        bool settings = args.IsSettingsSelected, fromSettings = SettingsPage.Visibility == Visibility.Visible;
        HomePage.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (settings)
        {
            HideError();
            return;
        }
        lastPage = (NavigationViewItem)args.SelectedItem;
        page = Enum.Parse<LauncherPage>((string)lastPage.Tag);
        focusFirstCard |= fromSettings;
        ShowCards();
    }

    private void OnSettingsEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Nav.SelectedItem = lastPage ?? AllItem;
    }

    // The launcher is created once per run, so each launch counts as one show.
    private void ShowStarPrompt()
    {
        VersionText.Text = $"OrchardScreen {typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion}";
        if (!SettingsStore.Load().StarPromptDue) return;
        Save(s => s with { StarPromptShows = s.StarPromptShows + 1 });
        StarPrompt.Visibility = Visibility.Visible;
        StarPrompt.IsOpen = true;
    }

    // Used by the prompt and by About, so starring from either ends the prompt.
    private void OnStar(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://github.com/shenxianovo/OrchardScreen") { UseShellExecute = true });
        Save(s => s with { StarPromptClosed = true });
        StarPrompt.IsOpen = false;
    }

    // Hidden for a connection or an error (a programmatic close), it can show again at the next launch.
    private void OnStarPromptClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        StarPrompt.Visibility = Visibility.Collapsed;
        if (args.Reason == InfoBarCloseReason.CloseButton) Save(s => s with { StarPromptClosed = true });
    }

    private void OnOpenMetrics(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsStore.MetricsDirectory);
        Process.Start(new ProcessStartInfo(SettingsStore.MetricsDirectory) { UseShellExecute = true });
    }

    // Reads up to the 64 MiB metrics budget, so the summary is built off the UI thread.
    private async void OnCopySummary(object sender, RoutedEventArgs e)
    {
        CopySummaryButton.IsEnabled = false;
        string result;
        try
        {
            string? summary = await Task.Run(() => MetricsReader.LatestSummary(SettingsStore.MetricsDirectory));
            result = summary is null ? Strings.SettingsNoSessions : CopyText(summary) ? Strings.SettingsCopied : Strings.SettingsCopyFailed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            result = Strings.SettingsReadFailed;
        }
        CopySummaryButton.Content = result;
        await Task.Delay(TimeSpan.FromSeconds(3));
        CopySummaryButton.Content = Strings.SettingsCopySummary;
        CopySummaryButton.IsEnabled = true;
    }

    // Windows refuses clipboard writes from a window that is not in the foreground.
    private static bool CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            if (!global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(package, null)) return false;
            // Keeps the text available after OrchardScreen exits.
            global::Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            return true;
        }
        catch (COMException) { return false; }
    }

    /// <summary>Back to the Macs, with the logins and pictures saved while the launcher was hidden.</summary>
    public void ShowHome()
    {
        saved = HostStore.Load();
        focusFirstCard = true;
        if (SettingsPage.Visibility == Visibility.Visible) Nav.SelectedItem = lastPage ?? AllItem;
        else ShowCards();
    }

    // Focus waits for the window to show.
    private void FocusAddWithoutSavedMacs(object sender, WindowActivatedEventArgs e)
    {
        Activated -= FocusAddWithoutSavedMacs;
        if (!cards.Values.Any(c => c.Host is not null)) AddButton.Focus(FocusState.Programmatic);
    }

    private void OnCardLoaded(object sender, RoutedEventArgs e)
    {
        if (focusCardId is null || (sender as FrameworkElement)?.Tag as string != focusCardId) return;
        focusCardId = null;
        ((Control)sender).Focus(FocusState.Programmatic);
    }

    /// <summary>Opens the sign-in dialog for a saved Mac, e.g. when its session asks the user to sign in again.
    /// A connection or dialog already in the launcher goes first; the launcher only comes to the front.</summary>
    public void Prefill(SavedHost host, bool focusPassword)
    {
        ShowHome();
        if (connection.IsConnecting || dialogOpen || confirm is not null) return;
        Fill(host);
        if (focusPassword)
        {
            PasswordBox.Password = "";
            savedPasswordShown = false;
        }
        // The dialog needs the window shown, which happens after this call.
        DispatcherQueue.TryEnqueue(() => ShowDialog(focusPassword ? PasswordBox : UserBox));
    }

    private void Fill(SavedHost host, bool editing = false)
    {
        SetLogin(host.Address, host.User);
        string? stored = CredentialStore.Read(host);
        PasswordBox.Password = stored ?? "";
        savedPasswordShown = stored != null;
        RememberBox.IsChecked = stored != null;
        form = new(host, editing);
    }

    private void ClearForm()
    {
        SetLogin("", "");
        PasswordBox.Password = "";
        savedPasswordShown = false;
        RememberBox.IsChecked = true;
        form = default;
    }

    private void SetLogin(string address, string user)
    {
        filled = (address, user);
        AddressBox.Text = address;
        UserBox.Text = user;
    }

    private void OnLoginChanged(object sender, TextChangedEventArgs e) => DropSavedPasswordIfEdited();

    // A saved password belongs to one account on one Mac; don't send it anywhere else. Connect checks too, since
    // TextChanged may come after an Enter typed right after an edit.
    private void DropSavedPasswordIfEdited()
    {
        if ((AddressBox.Text, UserBox.Text) == filled || !savedPasswordShown) return;
        PasswordBox.Password = "";
        savedPasswordShown = false;
    }

    private void OnAddMac(object sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting) return;
        ClearForm();
        ShowDialog(AddressBox);
    }

    private async void ShowDialog(Control focus)
    {
        if (confirm is not null) return;
        HideError();
        LoginDialog.Title = form.Header;
        DialogHint.Visibility = form.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        HideDialogError();
        dialogFocus = focus;
        if (dialogOpen)
        {
            focus.Focus(FocusState.Programmatic);
            return;
        }
        dialogOpen = true;
        try { await LoginDialog.ShowAsync(); }
        finally { dialogOpen = false; }
    }

    private void OnCardClick(object sender, RoutedEventArgs e) => OpenCard(CardOf(sender));

    private MacCard? CardOf(object? element) =>
        (element as FrameworkElement)?.Tag is string id && cards.TryGetValue(id, out var card) ? card : null;

    private void OpenCard(MacCard? card)
    {
        if (card is null || connection.IsConnecting) return;
        if (card.Host is { } host)
        {
            Open(host);
            return;
        }
        if (card.Mac is not { } mac) return;
        ClearForm();
        SetLogin(mac.Address, card.PrefillUser ?? "");
        form = new(null, false, mac.Name);
        ShowDialog(card.PrefillUser is null ? UserBox : PasswordBox);
    }

    private void Open(SavedHost host)
    {
        if (((App)Application.Current).ActivateViewer(host)) return;
        Fill(host);
        if (PasswordBox.Password.Length == 0)
        {
            ShowDialog(PasswordBox);
            return;
        }
        var now = host with { LastConnected = DateTimeOffset.Now };
        _ = ConnectAsync(now, PasswordBox.Password, form.Submit(now, rememberPassword: true), fromDialog: false);
    }

    private void OnCardMore(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        ((FrameworkElement)button.Parent).ContextFlyout.ShowAt(button);
    }

    // The menu opens from the card or its More button; both carry the card's Id.
    private void OnCardMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        ((MenuFlyoutItem)menu.Items[0]).Text = Strings.CommonConnect;
        ((MenuFlyoutItem)menu.Items[1]).Text = Strings.LauncherEdit;
        ((MenuFlyoutItem)menu.Items[2]).Text = Strings.CommonForget;
        menuCard = CardOf(menu.Target);
        var savedLogin = menuCard?.Host is not null ? Visibility.Visible : Visibility.Collapsed;
        menu.Items[1].Visibility = menu.Items[2].Visibility = savedLogin;
    }

    private void OnMenuConnect(object sender, RoutedEventArgs e)
    {
        if (menuCard is { } card) OpenCard(card);
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (menuCard?.Host is not { } host || connection.IsConnecting) return;
        Fill(host, editing: true);
        ShowDialog(AddressBox);
    }

    private async void OnForget(object sender, RoutedEventArgs e)
    {
        if (menuCard?.Host is not { } host || connection.IsConnecting || dialogOpen || confirm is not null) return;
        confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Language = InterfaceText.Tag,
            Title = LauncherText.ForgetTitle(host),
            Content = LauncherText.ForgetMessage(host),
            PrimaryButtonText = Strings.CommonForget,
            CloseButtonText = Strings.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally { confirm = null; }
        HostStore.Forget(host);
        CredentialStore.Delete(host);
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
            ShowError(LauncherText.DeletePictureError(host, error));
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => connection.CancelConnect();

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!dialogConnecting) return;
        // Cancel stops the connection and keeps what was typed, e.g. to fix a mistyped address.
        args.Cancel = true;
        connection.CancelConnect();
    }

    // The dialog stays open while it connects, so a wrong password can be retyped in place.
    private void OnDialogConnect(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (connection.IsConnecting || connection.Stopping.IsCancellationRequested) return;
        HideDialogError();
        DropSavedPasswordIfEdited();
        string password = PasswordBox.Password;
        var host = LauncherForm.Validate(AddressBox.Text, UserBox.Text, password, out var validation);
        if (host is null)
        {
            ShowDialogError(validation.Message);
            Control field = validation.Field switch
            {
                LoginField.Address => AddressBox,
                LoginField.Username => UserBox,
                _ => PasswordBox,
            };
            field.Focus(FocusState.Programmatic);
            return;
        }

        if (((App)Application.Current).ActivateViewer(host))
        {
            LoginDialog.Hide();
            return;
        }
        _ = ConnectAsync(host, password, form.Submit(host, RememberBox.IsChecked == true), fromDialog: true);
    }

    private async Task ConnectAsync(SavedHost host, string password, (bool RememberPassword, SavedHost? ReplacedHost) submitted,
        bool fromDialog)
    {
        HideError();
        SetBusy(true, fromDialog, saved.Find(h => h.Key == host.Key)?.DisplayName ?? host.Address);
        Exception? failure = null;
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
                        if (!StringComparer.OrdinalIgnoreCase.Equals(previous.Key, host.Key)) CredentialStore.Delete(previous);
                        if (previous.Key != host.Key) DeletePicture(previous);
                    }
                    saved = HostStore.Load();
                    ShowCards();
                    ((App)Application.Current).OpenViewer(accepted, host, settings, desktop, placement);
                    // Only once the viewer is open: if it can't start, the dialog shows why.
                    if (fromDialog)
                    {
                        dialogConnecting = false;
                        LoginDialog.Hide();
                    }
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
        if (!dialogOpen && !password)
        {
            ShowError(message);
            return;
        }
        if (!dialogOpen)
        {
            PasswordBox.Password = "";
            savedPasswordShown = false;
            ShowDialog(PasswordBox);
        }
        ShowDialogError(message);
        if (password)
        {
            PasswordBox.Focus(FocusState.Programmatic);
            PasswordBox.SelectAll();
        }
    }

    private void ShowDialogError(string message)
    {
        DialogError.Message = message;
        DialogError.IsOpen = true;
        DialogError.Visibility = Visibility.Visible;
    }

    private void HideDialogError()
    {
        DialogError.IsOpen = false;
        DialogError.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        StarPrompt.IsOpen = false;
        Error.Message = message;
        Error.Visibility = Visibility.Visible;
        Error.IsOpen = true;
    }

    private void HideError() => Error.IsOpen = false;
    private void OnErrorClosed(InfoBar sender, InfoBarClosedEventArgs args) => Error.Visibility = Visibility.Collapsed;

    private void SetBusy(bool busy, bool fromDialog, string? name = null)
    {
        if (busy) StarPrompt.IsOpen = false;
        // No other Mac, Edit or Forget while one connects.
        AddButton.IsEnabled = CardScroller.IsEnabled = !busy;
        if (fromDialog)
        {
            dialogConnecting = busy;
            DialogBusyText.Text = Strings.LoginConnecting;
            DialogBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled = !busy;
            LoginDialog.IsPrimaryButtonEnabled = !busy;
            return;
        }
        Busy.IsActive = busy;
        if (busy) ConnectingText.Text = LauncherText.Connecting(name);
        Connecting.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) CancelButton.Focus(FocusState.Programmatic);
    }
}
