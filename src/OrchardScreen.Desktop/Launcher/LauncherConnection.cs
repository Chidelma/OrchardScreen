using OrchardScreen.Client;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Desktop.Launcher;

/// <summary>The launcher owns the candidate until the window has successfully opened.</summary>
internal sealed class LauncherConnection : IAsyncDisposable
{
    private readonly ViewerConnection pending = new();

    public bool IsConnecting => pending.IsConnecting;
    public CancellationToken Stopping => pending.Stopping;
    public void CancelConnect() => pending.CancelConnect();
    public ValueTask DisposeAsync() => pending.DisposeAsync();

    public Task<bool> ConnectAsync(SavedHost host, string password,
        (bool RememberPassword, SavedHost? ReplacedHost) submitted, Settings settings, DesktopSize desktop,
        Action<SavedHost, string?, SavedHost?> savePassword, Action<SavedHost> deletePicture,
        Action<RfbSession, SavedHost> openViewer)
    {
        var next = new RfbSession(settings.CreateConnectionOptions(host, desktop));
        return OpenAsync(next, ct => next.ConnectAsync(_ => ValueTask.FromResult<string?>(password), ct),
            session =>
            {
                string name = session.DesktopName.Trim();
                var saved = host with { Name = name.Length > 0 ? name : null };
                HostStore.Remember(saved);
                savePassword(saved, submitted.RememberPassword ? password : null, submitted.ReplacedHost);
                if (submitted.ReplacedHost is { } previous)
                {
                    HostStore.Forget(previous);
                    deletePicture(previous);
                }
                openViewer(session, saved);
            }, () => SettingsStore.Update(s => s.WithConnection(DateOnly.FromDateTime(DateTime.Now))));
    }

    internal async Task<bool> OpenAsync(RfbSession next, Func<CancellationToken, Task> connect,
        Action<RfbSession> openViewer, Action recordUsage)
    {
        if (!await pending.ConnectAsync(next, connect, openViewer)) return false;
        // The viewer now owns the session. A local usage counter is optional.
        try { recordUsage(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return true;
    }
}
