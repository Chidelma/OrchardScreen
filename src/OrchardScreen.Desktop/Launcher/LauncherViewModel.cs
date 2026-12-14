using System.Security.Authentication;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Launcher;

internal readonly record struct LoginProgress(bool Busy, bool FromDialog, string? Name);
internal readonly record struct LoginFailure(string Message, bool FocusPassword);

/// <summary>One launcher, updated on its UI thread. The platform keeps focus while Groups is replaced.</summary>
public sealed partial class LauncherViewModel : ObservableObject
{
    private IReadOnlyList<SavedHost> saved = [];
    private IReadOnlyList<NearbyMac> nearby = [], tailnet = [];
    private string search = "";
    private readonly Func<SavedHost, string?> picture;
    private readonly Action<Func<Settings, Settings>> update;

    internal LauncherViewModel(Settings settings, bool videoAvailable = true, Func<SavedHost, string?>? picture = null,
        Action<Func<Settings, Settings>>? update = null)
    {
        this.picture = picture ?? ScreenPictures.Find;
        this.update = update ?? SettingsStore.Update;
        PicturesOn = settings.SaveScreenPictures;
        Groups = [];
        Layout = settings.Layout;
        Preferences = new(settings, videoAvailable, this.update);
    }

    internal bool PicturesOn { get; private set; }
    public SettingsViewModel Preferences { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title))]
    public partial LauncherPage Page { get; private set; }
    [ObservableProperty]
    public partial LauncherLayout Layout { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty), nameof(EmptyText))]
    public partial List<MacGroup> Groups { get; private set; }

    public string Title => MacCatalog.Title(Page);
    public string EmptyText => MacCatalog.Empty(Page, search.Length != 0);
    public bool IsEmpty => Groups.Count == 0;
    public bool HasSavedLogins => saved.Count != 0;
    public int NearbyCount => nearby.Count;
    public int TailnetCount => tailnet.Count;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoginTitle), nameof(ShowLoginHint))]
    internal partial LauncherForm Form { get; set; }
    public string LoginTitle => Form.Header;
    public bool ShowLoginHint => Form.IsEmpty;
    [ObservableProperty]
    internal partial LoginProgress Progress { get; private set; }
    internal LauncherConnection Connection { get; } = new();

    private string DisplayName(SavedHost host) =>
        saved.FirstOrDefault(h => h.Key == host.Key)?.DisplayName ?? host.Address;

    [RelayCommand]
    private void CancelConnect() => Connection.CancelConnect();

    // The view supplies platform credentials and placement. A cancelled attempt returns false and
    // keeps the form intact. Enable its fields before the view focuses a rejected password.
    internal async Task<LoginFailure?> RunLoginAsync(SavedHost host, bool fromDialog,
        Func<Task<bool>> connect, Action opened)
    {
        if (Progress.Busy || Connection.Stopping.IsCancellationRequested) return null;
        Progress = new(true, fromDialog, DisplayName(host));
        try
        {
            if (await connect() && !Connection.Stopping.IsCancellationRequested) opened();
            return null;
        }
        catch (Exception error)
        {
            return Connection.Stopping.IsCancellationRequested ? null :
                new(Errors.Describe(error, host), error is AuthenticationException);
        }
        finally
        {
            if (!Connection.Stopping.IsCancellationRequested) Progress = new(false, fromDialog, null);
        }
    }

    internal void SetLayout(LauncherLayout value)
    {
        if (Layout == value) return;
        update(s => s with { Layout = value });
        Layout = value;
    }

    internal void ShowSaved(IReadOnlyList<SavedHost> hosts)
    {
        saved = hosts;
        OnPropertyChanged(nameof(HasSavedLogins));
        Refresh();
    }

    internal void Navigate(LauncherPage page)
    {
        Page = page;
        Refresh();
    }

    internal void Search(string? value)
    {
        string next = value?.Trim() ?? "";
        if (search == next) return;
        search = next;
        Refresh();
    }

    internal void Discover(IReadOnlyList<NearbyMac> local, IReadOnlyList<NearbyMac> peers)
    {
        // Don't replace an unchanged card while the pointer is over it.
        if (MacCatalog.SameMacs(local, nearby) && MacCatalog.SameMacs(peers, tailnet)) return;
        (nearby, tailnet) = (local, peers);
        OnPropertyChanged(nameof(NearbyCount));
        OnPropertyChanged(nameof(TailnetCount));
        Refresh();
    }

    internal void SavePictures(bool on)
    {
        update(s => s with { SaveScreenPictures = on });
        PicturesOn = on;
        try { ScreenPictures.SetEnabled(on); }
        finally { Refresh(); }
    }

    private void Refresh()
    {
        Groups = MacCatalog.Groups(Page, saved, nearby, tailnet, search, DateTimeOffset.Now,
            host => PicturesOn ? picture(host) : null);
    }
}
