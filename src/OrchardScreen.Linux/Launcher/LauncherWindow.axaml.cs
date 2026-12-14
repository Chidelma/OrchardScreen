using System.Reflection;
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
using OrchardScreen.Desktop.Launcher;
using OrchardScreen.Desktop.Localization;
using OrchardScreen.Desktop.Resources;
using OrchardScreen.Media;

namespace OrchardScreen.Linux;

/// <summary>The Macs as cards or rows, a sign-in dialog, and a settings page for new connections.</summary>
public sealed partial class LauncherWindow : Window
{
    public LauncherViewModel ViewModel { get; }
    private LauncherConnection Connection => ViewModel.Connection;
    private bool savedPasswordShown, filling;
    private bool opening; // A card waits for the keyring before it connects.
    // What the launcher itself last put in the form. Avalonia raises TextChanged after the change, so a field that
    // still holds this value wasn't edited by the user.
    private (string Address, string User, string Password) filled = ("", "", "");
    private int fills; // Each fill or clear of the form; a password read for an older one is dropped.
    private readonly DiscoverySession discovery = new();
    private int lastPage;
    // The card to focus once it's laid out: the most recent Mac at launch, so Enter reconnects, or the focused card
    // after the cards were rebuilt.
    private string? focusCardId;
    private bool focusFirstCard = true;

    public static readonly FuncValueConverter<string?, Bitmap?> Picture = new(LoadPicture);

    public LauncherWindow() : this(new LauncherViewModel(SettingsStore.Load(), VideoAvailable)) { }

    internal LauncherWindow(LauncherViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        VersionText.Text = $"OrchardScreen {typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";
        RememberBox.IsVisible = CredentialStore.IsAvailable;
        DataContext = ViewModel;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LauncherViewModel.Groups)) ShowCards();
            if (args.PropertyName == nameof(LauncherViewModel.Progress)) SetBusy(ViewModel.Progress);
            if (args.PropertyName == nameof(LauncherViewModel.Layout)) ShowLayout(ViewModel.Layout);
        };
        ShowLayout(ViewModel.Layout);
        ViewModel.ShowSaved(HostStore.Load());
        SetUpForm();
        SideMenu.SelectedIndex = 0;
        Opened += (_, _) =>
        {
            if (!ViewModel.HasSavedLogins) AddButton.Focus();
        };
        SizeChanged += (_, e) => FitWidth(e.NewSize.Width);
        discovery.Changed += (macs, peers) => Dispatcher.UIThread.Post(() => ViewModel.Discover(macs, peers));
        PropertyChanged += async (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) discovery.Start();
            else await discovery.StopAsync();
        };
        if (IsVisible) discovery.Start();
        Closed += async (_, _) =>
        {
            await Task.WhenAll(discovery.StopAsync(), Connection.DisposeAsync().AsTask());
        };
    }

    private static Bitmap? LoadPicture(string? path)
    {
        if (path is null) return null;
        try { return new Bitmap(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private void SetUpForm()
    {
        if (!ViewModel.Preferences.VideoAvailable) VideoDescription.Text = Strings.SettingsVideoUnavailable;
        PicturesSwitch.IsChecked = ViewModel.PicturesOn;
        PasswordBox.TextChanged += (_, _) => OnFormEdited();
        RememberBox.IsCheckedChanged += (_, _) => { if (!filling) fills++; };
        PicturesSwitch.IsCheckedChanged += (_, _) => SavePictures(PicturesSwitch.IsChecked == true);
    }

    private void SavePictures(bool on)
    {
        try { ViewModel.SavePictures(on); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError(LauncherText.DeletePicturesError(error));
        }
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

    private void ShowCards()
    {
        var groups = ViewModel.Groups;
        if (FocusManager?.GetFocusedElement() is Control { DataContext: MacCard focused } control && GroupList.IsVisualAncestorOf(control))
            focusCardId = focused.Id;
        if (focusFirstCard)
        {
            focusFirstCard = false;
            focusCardId = groups.SelectMany(g => g.Cards).FirstOrDefault(c => c.Host is not null)?.Id;
            if (focusCardId is null) AddButton.Focus();
        }
        GroupList.ItemsSource = groups;
        NearbyCount.Text = ViewModel.NearbyCount > 0 ? $"{ViewModel.NearbyCount}" : "";
        TailscaleCount.Text = ViewModel.TailnetCount > 0 ? $"{ViewModel.TailnetCount}" : "";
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
        ToolTip.SetTip(SettingsButton, narrow ? Strings.SettingsTitle : null);
        AddText.IsVisible = !narrow;
        ToolTip.SetTip(AddButton, narrow ? Strings.LauncherAdd : null);
        SearchBox.Width = narrow ? 160 : 200;
    }

    private void OnLayout(object? sender, RoutedEventArgs e)
    {
        var layout = ReferenceEquals(sender, ListButton) ? LauncherLayout.List : LauncherLayout.Gallery;
        if (layout == ViewModel.Layout) ShowLayout(layout);
        else ViewModel.SetLayout(layout);
    }

    private void ShowLayout(LauncherLayout layout)
    {
        GalleryButton.IsChecked = layout == LauncherLayout.Gallery;
        ListButton.IsChecked = layout == LauncherLayout.List;
        GroupList.ItemTemplate = (Avalonia.Controls.Templates.IDataTemplate)Resources[layout == LauncherLayout.List ? "ListGroup" : "GalleryGroup"]!;
    }

    private void OnSearch(object? sender, TextChangedEventArgs e) => ViewModel.Search(SearchBox.Text);

    private void OnNavigate(object? sender, SelectionChangedEventArgs e)
    {
        if (SideMenu.SelectedItem is not ListBoxItem { Tag: string tag }) return;
        lastPage = SideMenu.SelectedIndex;
        var page = Enum.Parse<LauncherPage>(tag);
        CancelOpening();
        focusFirstCard |= SettingsPage.IsVisible;
        ShowSettings(false);
        ViewModel.Navigate(page);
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
        else if (e.Key == Key.Escape && Connection.IsConnecting)
        {
            e.Handled = true;
            ViewModel.CancelConnectCommand.Execute(null);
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
        focusFirstCard = true;
        ViewModel.ShowSaved(HostStore.Load());
        if (SettingsPage.IsVisible) SideMenu.SelectedIndex = lastPage;
    }

    private bool Busy => Connection.IsConnecting || opening;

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
        ViewModel.Form = new(host, editing);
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
        ViewModel.Form = default;
    }

    private void ShowDialog(Control focus)
    {
        HideError();
        DialogErrorBar.IsVisible = false;
        SetDialogVisible(true);
        focus.Focus();
    }

    // While it's open the launcher behind it takes no input, so Tab stays in the dialog.
    private void SetDialogVisible(bool visible)
    {
        LoginOverlay.IsVisible = visible;
        SidePane.IsEnabled = MainPane.IsEnabled = !visible;
    }

    // While it connects, Cancel and Escape stop the connection and keep what was typed, e.g. to fix a mistyped address.
    private void CloseDialog()
    {
        if (Connection.IsConnecting)
        {
            ViewModel.CancelConnectCommand.Execute(null);
            return;
        }
        SetDialogVisible(false);
        ClearForm();
    }

    private void OnDialogCancel(object? sender, RoutedEventArgs e) => CloseDialog();

    private void OnAddMac(object? sender, RoutedEventArgs e)
    {
        if (Connection.IsConnecting) return;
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
        ViewModel.Form = new(null, false, mac.Name);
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
        bool forget = await ConfirmDialog.Show(this, LauncherText.ForgetTitle(host),
            LauncherText.ForgetMessage(host), Strings.CommonForget);
        if (!forget || Busy) return;
        HostStore.Forget(host);
        _ = CredentialStore.DeleteAsync(host);
        DeletePicture(host);
        if (ViewModel.Form.Host?.Key == host.Key) ClearForm();
        ViewModel.ShowSaved(HostStore.Load());
    }

    private void DeletePicture(SavedHost host)
    {
        try { ScreenPictures.Delete(host); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError(LauncherText.DeletePictureError(host, error));
        }
    }

    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnConnect(sender, new RoutedEventArgs());
    }

    private async void OnConnect(object? sender, RoutedEventArgs e)
    {
        if (Connection.IsConnecting || Connection.Stopping.IsCancellationRequested) return;
        bool fromDialog = LoginOverlay.IsVisible;
        HideError();
        DialogErrorBar.IsVisible = false;
        string password = PasswordBox.Text ?? "";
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
            field.Focus();
            return;
        }

        if (((App)Application.Current!).ActivateViewer(host))
        {
            SetDialogVisible(false);
            return;
        }
        var submitted = ViewModel.Form.Submit(host, RememberBox.IsVisible && RememberBox.IsChecked == true);
        Task<bool> Connect()
        {
            var stored = SettingsStore.Load();
            var settings = stored with { Video = stored.Video && VideoAvailable };
            var placement = settings.Resolution == DesktopResolution.MatchWindow ? ViewerPlacement.ForWindow(this) : null;
            var desktop = settings.InitialSize(placement?.Desktop);
            return Connection.ConnectAsync(host, password, submitted, settings, desktop, SavePassword, DeletePicture,
                (session, saved) => ((App)Application.Current!).OpenViewer(session, saved, settings, desktop, placement));
        }

        void OpenedViewer()
        {
            SetDialogVisible(false);
            ClearForm();
            ViewModel.ShowSaved(HostStore.Load());
        }

        if (await ViewModel.RunLoginAsync(host, fromDialog, Connect, OpenedViewer) is { } failure)
            ShowFailure(failure);
    }

    // A wrong saved password opens the dialog, so it can be typed again.
    private void ShowFailure(LoginFailure failure)
    {
        var (message, password) = failure;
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

    private void SetBusy(LoginProgress progress)
    {
        var (busy, fromDialog, name) = progress;
        // No other Mac, Edit or Forget while one connects.
        AddButton.IsEnabled = SettingsButton.IsEnabled = CardScroller.IsEnabled = !busy;
        if (fromDialog)
        {
            DialogBusyText.Text = Strings.LoginConnecting;
            DialogBusy.IsVisible = busy;
            AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = RememberBox.IsEnabled = ConnectButton.IsEnabled = !busy;
            return;
        }
        if (busy) ConnectingText.Text = LauncherText.Connecting(name);
        Connecting.IsVisible = busy;
        if (busy) CancelButton.Focus();
    }
}
