using Microsoft.UI.Xaml;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Rendering;

namespace OrchardScreen.Windows;

/// <summary>The launcher hides while a Mac is open. Closing the last window quits;
/// Disconnect and Sign in bring the launcher back.</summary>
public partial class App : Application
{
    private readonly List<ViewerWindow> viewers = [];
    private LauncherWindow? launcher;

    public App()
    {
        InterfaceText.Apply(SettingsStore.Load().Language);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args) => ShowLauncher();

    public void ShowLauncher(SavedHost? host = null, bool focusPassword = false)
    {
        if (launcher == null)
        {
            launcher = new LauncherWindow();
            launcher.Closed += (_, _) => launcher = null;
        }
        if (host != null) launcher.Prefill(host, focusPassword);
        else launcher.ShowHome();
        launcher.AppWindow.Show();
        launcher.Activate();
    }

    /// <summary>Brings an open window for this Mac and account to the front. One that's closing, e.g. right after
    /// Disconnect, stays in <see cref="viewers"/> until it has cleaned up, but doesn't count.</summary>
    public bool ActivateViewer(SavedHost host)
    {
        var viewer = viewers.Find(v => v.Host.Key == host.Key && !v.IsClosed);
        if (viewer == null) return false;
        viewer.Activate();
        launcher?.AppWindow.Hide();
        return true;
    }

    internal void OpenViewer(RfbSession session, SavedHost host, Settings settings, DesktopSize desktop, ViewerPlacement? placement)
    {
        var viewer = new ViewerWindow(session, host, settings, desktop, placement);
        try
        {
            viewer.Start(session, settings, desktop);
            viewers.Add(viewer);
            viewer.Activate();
            launcher?.AppWindow.Hide();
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
        if (viewers.Count == 0 && launcher is { AppWindow.IsVisible: false }) launcher.Close();
    }
}
