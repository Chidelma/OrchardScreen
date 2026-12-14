using CommunityToolkit.Mvvm.Input;
using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Clipboard;

/// <summary>One clipboard worker per window, with a new binding for every connection.
/// Attach, Detach and the preference run on the UI thread. Clipboard operations run on the worker.</summary>
internal abstract partial class ClipboardSession(bool enabled, Action<string> notify, Action<bool> updateMenu,
    Action<bool> savePreference) : IAsyncDisposable
{
    private readonly ClipboardPreference preference = new(enabled, updateMenu, savePreference);
    private ClipboardBinding? binding;
    protected Action<string> Notify { get; } = notify;
    protected ClipboardState State { get; set; } = null!;
    protected bool Attached => Volatile.Read(ref binding) != null;
    public bool Enabled => preference.Enabled;

    protected abstract Task Invoke(Action work);
    protected abstract Task StopAsync();
    // Windows receives change notifications. Linux reads on activation and before pasting.
    protected virtual bool RefreshLocal() => false;

    protected async void Post(Action work)
    {
        try { await Invoke(work).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        catch (Exception e) { Notify(ClipboardState.ErrorNotice(e)); }
    }

    public async void Attach(RfbSession session)
    {
        Detach();
        var owner = new ClipboardBinding(session);
        Volatile.Write(ref binding, owner);
        owner.Changed = () => Post(() => { if (Volatile.Read(ref binding) == owner) State.MacChanged(); });
        owner.UserChanged = () => Post(() => { if (Volatile.Read(ref binding) == owner) State.UserSessionChanged(); });
        session.UserSessionChanged += owner.UserChanged;
        session.ClipboardChanged += owner.Changed;
        var permit = preference.Token;
        bool sync = preference.Enabled, monitorFailed = false;
        try
        {
            await Invoke(() =>
            {
                if (Volatile.Read(ref binding) != owner) return;
                // Turned off while this waited: nothing reads the local clipboard.
                if (sync && !permit.IsCancellationRequested) RefreshLocal();
                try { State.Attach(owner, sync, owner.Disconnected.Token, permit); }
                catch { monitorFailed = !State.Enabled; throw; }
            });
        }
        catch (Exception error)
        {
            if (binding != owner || permit.IsCancellationRequested) return;
            if (monitorFailed) preference.EnableFailed(permit);
            Notify(ClipboardState.ErrorNotice(error));
        }
    }

    public void Detach()
    {
        var old = Interlocked.Exchange(ref binding, null);
        if (old == null) return;
        old.Session.ClipboardChanged -= old.Changed;
        old.Session.UserSessionChanged -= old.UserChanged;
        old.Disconnected.Cancel();
        Post(() =>
        {
            try { State.Detach(); }
            finally { old.Disconnected.Dispose(); }
        });
    }

    /// <summary>The viewer became active: a copy made in another app is read now, and sent if it changed.</summary>
    public void Activated() => Post(() =>
    {
        if (ReadLocalCopy()) State.Reconcile();
    });

    /// <summary>Command+V is about to reach the Mac: waits until the latest local copy has been sent there.</summary>
    public async Task BeforePaste(CancellationToken ct)
    {
        Task ready = Task.CompletedTask;
        try
        {
            await Invoke(() => ready = ReadLocalCopy() ? State.BeforePaste() : Task.CompletedTask).WaitAsync(ct).ConfigureAwait(false);
            await ready.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { Notify(ClipboardState.ErrorNotice(error)); }
    }

    // Platforms without local clipboard notifications check the sequence here, on the clipboard worker.
    // With sync off, nothing reads the local clipboard.
    private bool ReadLocalCopy()
    {
        if (Volatile.Read(ref binding) == null || !preference.Enabled) return false;
        if (RefreshLocal()) State.OwnershipLost();
        return true;
    }

    // Both menus and toolbars use the same command. While the Mac is acknowledging a change,
    // CanExecute is false and Enabled continues to reflect the accepted state.
    [RelayCommand]
    private async Task ToggleAsync()
    {
        try { await preference.SetAsync(!Enabled, EnableAsync, SettleAsync); }
        catch (Exception error) { Notify(ClipboardState.ErrorNotice(error)); }
    }

    private Task EnableAsync(CancellationToken token) => Invoke(() =>
    {
        if (token.IsCancellationRequested) return;
        RefreshLocal();
        State.Enable(token);
    });

    /// <summary>Stops publishing and keeps the last Mac copy available to paste after the viewer closes.</summary>
    public async Task SettleAsync()
    {
        preference.StopPublishing();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        try { await Invoke(() => State.Settle(ct)).WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        Detach();
        await StopAsync().ConfigureAwait(false);
    }
}
