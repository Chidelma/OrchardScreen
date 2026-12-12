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
using OrchardScreen.Viewer.Sessions;
using Windows.ApplicationModel.DataTransfer;

namespace OrchardScreen.Windows;

/// <summary>The Macs as picture cards or rows, with a side menu for Recent, Nearby and On Tailscale, a sign-in dialog
/// for a new or changed login, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling, dialogOpen, dialogConnecting, picturesOn;
    private MacCard? menuCard;
    private LauncherForm form;
    private LauncherPage page = LauncherPage.All;
    private List<SavedHost> saved = [];
    private List<NearbyMac> nearby = [], tailnet = [];
    // The cards shown, by Id. A card element carries only its Id: a managed object set as XAML data doesn't come back
    // from DataContext under NativeAOT.
    private readonly Dictionary<string, MacCard> cards = [];
    private Control? dialogFocus;
    private readonly DiscoverySession discovery = new();
    private static readonly DesktopResolution[] Resolutions =
        [DesktopResolution.MatchWindow, DesktopResolution.FullHd, DesktopResolution.Retina2x, DesktopResolution.UltraHd, DesktopResolution.MacMainDisplay];

    public LauncherWindow()
    {
        InitializeComponent();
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
        LoadSettings();
        Nav.SelectedItem = AllItem;
        ShowStarPrompt();
        Activated += FocusFirstStep;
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

    // Each round rebuilds the cards only when a Mac came or went, so a card under the pointer isn't replaced.
    private void ShowNearby(IReadOnlyList<NearbyMac> macs, IReadOnlyList<NearbyMac> peers)
    {
        if (macs.SequenceEqual(nearby) && peers.SequenceEqual(tailnet)) return;
        (nearby, tailnet) = ([.. macs], [.. peers]);
        ShowCards();
    }

    // A concrete List lets CsWinRT generate the list's WinRT wrapper at build time. Under NativeAOT an interface such
    // as IReadOnlyList<T> has none, and the first card would end the app with CLASS_E_CLASSNOTAVAILABLE.
    private void ShowCards()
    {
        saved = HostStore.Load();
        bool searching = SearchBox.Text.Trim().Length > 0;
        List<MacGroup> groups = MacCatalog.Groups(page, saved, nearby, tailnet, SearchBox.Text, DateTimeOffset.Now,
            host => picturesOn ? ScreenPictures.Find(host) : null);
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

    public static string NoPictureText(SavedHost? host) => host is null ? "Not signed in yet" : "No picture yet";

    public static string KindText(MacCardKind kind) => kind switch
    {
        MacCardKind.Recent => "Recent",
        MacCardKind.Nearby => "Nearby",
        _ => "On Tailscale",
    };

    public static Visibility Shown(string text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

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
        MetricsSwitch.IsOn = settings.SaveMetrics;
        PicturesSwitch.IsOn = picturesOn = settings.SaveScreenPictures;
        ShowLayout(settings.Layout);
        ResolutionBox.SelectionChanged += (_, _) =>
        {
            if (ResolutionBox.SelectedIndex >= 0) Save(s => s with { Resolution = Resolutions[ResolutionBox.SelectedIndex] });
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
        if (!on)
        {
            try { ScreenPictures.DeleteAll(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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
        bool settings = args.IsSettingsSelected;
        HomePage.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (settings)
        {
            HideError();
            return;
        }
        page = Enum.Parse<LauncherPage>((string)((NavigationViewItem)args.SelectedItem).Tag);
        ShowCards();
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
            result = summary is null ? "No recorded sessions" : CopyText(summary) ? "Copied" : "Couldn't copy. Try again";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            result = "Couldn't read metrics";
        }
        CopySummaryButton.Content = result;
        await Task.Delay(TimeSpan.FromSeconds(3));
        CopySummaryButton.Content = "Copy last session summary";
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

    /// <summary>Back to the Macs, with pictures and logins saved since the launcher was hidden.</summary>
    public void ShowHome()
    {
        if (SettingsPage.Visibility == Visibility.Visible) Nav.SelectedItem = AllItem;
        else ShowCards();
    }

    private void FocusFirstStep(object sender, WindowActivatedEventArgs e)
    {
        Activated -= FocusFirstStep;
        // The cards are laid out after the first activation.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusFirstCard);
    }

    /// <summary>Enter reconnects to the most recent Mac.</summary>
    private void FocusFirstCard()
    {
        if (GroupList.TryGetElement(0) is { } group && FirstRepeater(group)?.TryGetElement(0) is Grid { Children: [Button card, ..] })
            card.Focus(FocusState.Programmatic);
    }

    private static ItemsRepeater? FirstRepeater(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ItemsRepeater ?? FirstRepeater(child)) is { } repeater) return repeater;
        }
        return null;
    }

    /// <summary>Opens the sign-in dialog for a saved Mac, e.g. when its session asks the user to sign in again.</summary>
    public void Prefill(SavedHost host, bool focusPassword)
    {
        ShowHome();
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
        filling = true;
        AddressBox.Text = host.Address;
        UserBox.Text = host.User;
        filling = false;
        string? stored = CredentialStore.Read(host);
        PasswordBox.Password = stored ?? "";
        savedPasswordShown = stored != null;
        RememberBox.IsChecked = stored != null;
        form = new(host, editing);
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
    }

    // A saved password belongs to one account on one Mac; don't send it anywhere else.
    private void OnLoginChanged(object sender, TextChangedEventArgs e)
    {
        if (filling || !savedPasswordShown) return;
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
        HideError();
        LoginDialog.Title = form.Header;
        DialogHint.Visibility = form.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        DialogError.IsOpen = false;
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
        var login = HostStore.SelectDiscoveryLogin(saved, mac);
        if (login.Open is { } match)
        {
            Open(match);
            return;
        }
        ClearForm();
        filling = true;
        AddressBox.Text = mac.Address;
        UserBox.Text = login.PrefillUser ?? "";
        filling = false;
        form = new(null, false, mac.Name);
        ShowDialog(login.PrefillUser is null ? UserBox : PasswordBox);
    }

    /// <summary>One click: a saved password connects at once; without one, the dialog asks for it.</summary>
    private void Open(SavedHost host)
    {
        if (((App)Application.Current).ActivateViewer(host)) return;
        Fill(host);
        if (PasswordBox.Password.Length == 0)
        {
            ShowDialog(PasswordBox);
            return;
        }
        var submitted = form.Submit(host with { LastConnected = DateTimeOffset.Now }, rememberPassword: true);
        _ = ConnectAsync(host with { LastConnected = DateTimeOffset.Now }, PasswordBox.Password, submitted, fromDialog: false);
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e) => ShowConnectHint(sender, Visibility.Visible);
    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e) => ShowConnectHint(sender, Visibility.Collapsed);

    private static void ShowConnectHint(object card, Visibility visibility)
    {
        if (((FrameworkElement)card).FindName("ConnectHint") is UIElement hint) hint.Visibility = visibility;
    }

    private void OnCardMore(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        ((FrameworkElement)button.Parent).ContextFlyout.ShowAt(button);
    }

    // The menu opens from the card or its More button; both carry the card's Mac.
    private void OnCardMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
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
        if (menuCard?.Host is not { } host) return;
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Forget {host.DisplayName}?",
            Content = $"This removes {host.Login} from Recent and deletes its saved password and screen picture.",
            PrimaryButtonText = "Forget",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        HostStore.Forget(host);
        CredentialStore.Delete(host);
        DeletePicture(host);
        if (form.Host?.Key == host.Key) ClearForm();
        ShowCards();
    }

    private static void DeletePicture(SavedHost host)
    {
        try { ScreenPictures.Delete(host); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => connection.CancelConnect();

    // Cancel and Escape close the dialog and stop a connection it started.
    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (dialogConnecting) connection.CancelConnect();
    }

    // The dialog stays open while it connects, so a wrong password can be retyped in place.
    private void OnDialogConnect(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (connection.IsConnecting || connection.Stopping.IsCancellationRequested) return;
        DialogError.IsOpen = false;
        if (!HostStore.TryParseAddress(AddressBox.Text, out string address, out int port))
        {
            ShowDialogError(AddressBox.Text.Trim().Length == 0 ? "Enter your Mac's address, such as mac-mini.local or 192.168.1.20."
                : "Enter a valid address, such as mac-mini.local, 192.168.1.20, or mac-mini.local:5900.");
            AddressBox.Focus(FocusState.Programmatic);
            return;
        }
        string user = UserBox.Text.Trim(), password = PasswordBox.Password;
        if (user.Length == 0 || password.Length == 0)
        {
            ShowDialogError(user.Length > 0 ? "Enter your password."
                : password.Length > 0 ? "Enter your Mac username." : "Enter your Mac username and password.");
            (user.Length == 0 ? (Control)UserBox : PasswordBox).Focus(FocusState.Programmatic);
            return;
        }

        var host = new SavedHost(address, port, user, DateTimeOffset.Now);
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
        SetBusy(true, fromDialog, saved.Find(h => h.Key == host.Key)?.DisplayName ?? host.Address);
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
                        {
                            CredentialStore.Delete(previous);
                            DeletePicture(previous);
                        }
                    }
                    if (fromDialog)
                    {
                        dialogConnecting = false;
                        LoginDialog.Hide();
                    }
                    ShowCards();
                    ((App)Application.Current).OpenViewer(accepted, host, settings, desktop, placement);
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
        AddButton.IsEnabled = !busy;
        if (fromDialog)
        {
            dialogConnecting = busy;
            if (busy) DialogBusyText.Text = $"Connecting to {name}…";
            DialogBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled = !busy;
            LoginDialog.IsPrimaryButtonEnabled = !busy;
            return;
        }
        Busy.IsActive = busy;
        if (busy) ConnectingText.Text = $"Connecting to {name}…";
        Connecting.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) CancelButton.Focus(FocusState.Programmatic);
    }
}
