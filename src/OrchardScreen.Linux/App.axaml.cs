using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Viewer.Resources;

namespace OrchardScreen.Linux;

/// <summary>The launcher hides while a Mac is open. Closing the last window quits;
/// Disconnect and Sign in bring the launcher back.</summary>
public partial class App : Application
{
    private readonly List<ViewerWindow> viewers = [];
    private LauncherWindow? launcher;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["StringTextFlyoutCutText"] = Strings.CommonCut;
        Resources["StringTextFlyoutCopyText"] = Strings.CommonCopy;
        Resources["StringTextFlyoutPasteText"] = Strings.CommonPaste;
        Resources["StringScrollBarScrollHere"] = Strings.CommonScrollHere;
        Resources["StringScrollBarTop"] = Strings.CommonScrollTop;
        Resources["StringScrollBarBottom"] = Strings.CommonScrollBottom;
        Resources["StringScrollBarPageUp"] = Strings.CommonPageUp;
        Resources["StringScrollBarPageDown"] = Strings.CommonPageDown;
        Resources["StringScrollBarScrollUp"] = Strings.CommonScrollUp;
        Resources["StringScrollBarScrollDown"] = Strings.CommonScrollDown;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime) ShowLauncher();
        base.OnFrameworkInitializationCompleted();
    }

    public void ShowLauncher(SavedHost? host = null, bool focusPassword = false)
    {
        if (launcher == null)
        {
            launcher = new LauncherWindow();
            launcher.Closed += (_, _) =>
            {
                launcher = null;
                if (viewers.Count == 0) Quit();
            };
        }
        if (host != null) launcher.Prefill(host, focusPassword);
        else launcher.ShowHome();
        launcher.Show();
        launcher.Activate();
    }

    /// <summary>Brings an open window for this Mac and account to the front. One that's closing, e.g. right after
    /// Disconnect, stays in <see cref="viewers"/> until it has cleaned up, but doesn't count.</summary>
    public bool ActivateViewer(SavedHost host)
    {
        var viewer = viewers.Find(v => v.Host.Key == host.Key && !v.IsClosed);
        if (viewer == null) return false;
        viewer.Activate();
        launcher?.Hide();
        return true;
    }

    internal void OpenViewer(RfbSession session, SavedHost host, Settings settings, DesktopSize desktop, ViewerPlacement? placement)
    {
        var viewer = new ViewerWindow(session, host, settings, placement);
        try
        {
            viewer.Start(session, settings, desktop);
            viewers.Add(viewer);
            viewer.Show();
            launcher?.Hide();
        }
        catch
        {
            viewer.Close();
            throw;
        }
    }

    public void ViewerClosed(ViewerWindow viewer)
    {
        viewers.Remove(viewer);
        // A hidden launcher would keep the process alive with no visible window.
        if (viewers.Count == 0 && launcher is { IsVisible: false }) launcher.Close();
        else if (viewers.Count == 0 && launcher is null) Quit();
    }

    private async void Quit()
    {
        // A Forget or a password save may still wait for the keyring; each gives up after a minute.
        await CredentialStore.Changes;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }
}
