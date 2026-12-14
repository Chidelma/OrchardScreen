namespace OrchardScreen.Desktop.Clipboard;

// Owned by the UI. Revoking this token also stops publications already queued on the clipboard thread.
internal sealed class ClipboardPreference(bool enabled, Action<bool> updateMenu, Action<bool> savePreference)
{
    private CancellationTokenSource? permit = enabled ? new() : null;
    internal bool Enabled { get; private set; } = enabled;
    internal CancellationToken Token => permit?.Token ?? new CancellationToken(true);

    internal void StopPublishing()
    {
        permit?.Cancel();
        permit?.Dispose();
        permit = null;
    }

    internal void EnableFailed(CancellationToken token)
    {
        if (token != Token) return;
        StopPublishing();
        updateMenu(Enabled = false);
    }

    internal async Task SetAsync(bool value, Func<CancellationToken, Task> enable, Func<Task> settle)
    {
        if (Enabled == value) return;
        if (!value)
        {
            StopPublishing();
            updateMenu(Enabled = false);
            savePreference(false);
            await settle();
            return;
        }
        permit = new();
        var token = Token;
        try { await enable(token); }
        catch { EnableFailed(token); throw; }
        if (token == Token)
        {
            updateMenu(Enabled = true);
            savePreference(true);
        }
    }
}
