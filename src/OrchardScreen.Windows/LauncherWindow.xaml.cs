using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using OrchardScreen.Client;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Sessions;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace OrchardScreen.Windows;

/// <summary>Saved Macs as one-click cards, a form for a new one, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    private readonly ViewerConnection connection = new();
    private bool savedPasswordShown, filling, focusFirstRecent;
    private SavedHost? menuHost;
    private LauncherForm form;
    private NearbyMacBrowser? nearby;
    private readonly TailscaleMacFinder tailscale = new();
    private CancellationTokenSource? nearbyStop;
    private static readonly DesktopResolution[] Resolutions =
        [DesktopResolution.MatchWindow, DesktopResolution.FullHd, DesktopResolution.Retina2x, DesktopResolution.UltraHd, DesktopResolution.MacMainDisplay];

    public LauncherWindow()
    {
        InitializeComponent();
        NativeWindow.SetAppIcon(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // A fixed-size dialog: the page is laid out for this width, and the list scrolls when it grows.
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsResizable = presenter.IsMaximizable = false;
        PlaceAtCentre(width: 520, height: 680);
        LoadSettings();
        ShowRecent();
        ShowStarPrompt();
        Activated += FocusFirstStep;
        StartNearby();
        AppWindow.Changed += (_, args) =>
        {
            if (!args.DidVisibilityChange) return;
            if (AppWindow.IsVisible) StartNearby();
            else StopNearby();
        };
        Closed += async (_, _) =>
        {
            StopNearby();
            nearby?.Dispose();
            await connection.DisposeAsync();
        };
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
                nearby.Changed += _ => DispatcherQueue.TryEnqueue(ShowNearby);
                tailscale.Changed += _ => DispatcherQueue.TryEnqueue(ShowNearby);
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

    // A concrete List lets CsWinRT generate the list's WinRT wrapper at build time. Under NativeAOT an interface such
    // as IReadOnlyList<T> has none, and the first nearby Mac would end the app with CLASS_E_CLASSNOTAVAILABLE.
    private void ShowNearby()
    {
        var macs = nearby is null ? new List<NearbyMac>() : new List<NearbyMac>(nearby.Macs);
        var tailnet = new List<NearbyMac>(TailscaleMacFinder.Without(tailscale.Macs, macs));
        NearbyList.ItemsSource = macs;
        NearbySection.Visibility = macs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TailscaleList.ItemsSource = tailnet;
        TailscaleSection.Visibility = tailnet.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A Mac with a saved login connects like its Recent card; another one fills the form with its address.</summary>
    private void OnNearbyClick(object sender, RoutedEventArgs e)
    {
        if (connection.IsConnecting) return;
        var mac = (NearbyMac)((FrameworkElement)sender).DataContext;
        if (HostStore.FindSaved(Recent, mac) is { } saved)
        {
            if (((App)Application.Current).ActivateViewer(saved)) return;
            Fill(saved);
            if (PasswordBox.Password.Length > 0) OnConnect(sender, e);
            else PasswordBox.Focus(FocusState.Programmatic);
            return;
        }
        ClearForm();
        filling = true;
        AddressBox.Text = mac.Address;
        filling = false;
        form = new(null, false, mac.Name);
        UpdateFormHeader();
        UserBox.Focus(FocusState.Programmatic);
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
        MetricsSwitch.IsOn = settings.SaveMetrics;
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
    }

    private static void Save(Func<Settings, Settings> change) => SettingsStore.Save(change(SettingsStore.Load()));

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
        ClearFormButton.Visibility = form.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        FormHeaderRow.Visibility = form.IsEmpty && Recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
                next.Focus(FocusState.Programmatic);
                if (next == PasswordBox) PasswordBox.SelectAll();
            }
        }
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

    private void SetBusy(bool busy, string? name = null)
    {
        Busy.IsActive = busy;
        if (busy) StarPrompt.IsOpen = false;
        if (busy) ConnectingText.Text = $"Connecting to {name}…";
        Connecting.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled =
            ConnectButton.IsEnabled = ClearFormButton.IsEnabled = RecentList.IsEnabled = NearbyList.IsEnabled = TailscaleList.IsEnabled =
            SettingsButton.IsEnabled = !busy;
        if (busy) CancelButton.Focus(FocusState.Programmatic);
    }
}
