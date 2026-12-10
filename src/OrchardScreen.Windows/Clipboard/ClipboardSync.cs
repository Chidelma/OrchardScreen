using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Windows.Clipboard;

internal sealed class ClipboardSync : IAsyncDisposable
{
    private readonly ClipboardThread thread;
    private readonly Action<string> notice;
    private ClipboardState state = null!;
    private WindowsClipboard windows = null!;
    private Binding? binding;
    private SuspendNotification? power;
    private readonly ClipboardPreference preference;

    // notify posts to the viewer's DispatcherQueue. Neither notices nor rendering wait for the UI.
    internal ClipboardSync(bool enabled, Action<string> notify, Action<bool> updateMenu, Action<bool> savePreference)
    {
        preference = new(enabled, updateMenu, savePreference);
        notice = notify;
        thread = new ClipboardThread(hwnd =>
        {
            windows = new(hwnd);
            state = new(windows, ClipboardImages.FromMacAsync, ClipboardImages.DibToPngAsync, Post);
            state.Notice += notify;
        }, Dispatch);
        Post(() => power = new SuspendNotification(OnSuspend));
    }

    private void OnSuspend()
    {
        // This is the power manager's thread. The STA owns the clipboard; the UI owns neither wait.
        if (Volatile.Read(ref binding) == null) return;
        try { state.SuspendAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception error) { notice($"Clipboard: {error.Message}"); }
    }

    private void Dispatch(uint message, uint format)
    {
        try
        {
            switch (message)
            {
                case ClipboardThread.ClipboardUpdate: state.Reconcile(); break;
                case ClipboardThread.RenderFormat: state.Render(windows.Flavor(format)); break;
                case ClipboardThread.RenderAllFormats: state.RenderAll(); break;
                case ClipboardThread.DestroyClipboard: state.OwnershipLost(); break;
            }
        }
        catch (Exception e) { notice($"Clipboard: {e.Message}"); }
    }

    private async void Post(Action work)
    {
        try { await thread.Invoke(work).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        catch (Exception e) { notice($"Clipboard: {e.Message}"); }
    }

    public async void Attach(RfbSession session)
    {
        Detach();
        var owner = new Binding(session);
        Volatile.Write(ref binding, owner);
        owner.Changed = () => Post(() => { if (Volatile.Read(ref binding) == owner) state.MacChanged(); });
        owner.UserChanged = () => Post(() => { if (Volatile.Read(ref binding) == owner) state.UserSessionChanged(); });
        session.UserSessionChanged += owner.UserChanged;
        session.ClipboardChanged += owner.Changed;
        var permit = preference.Token;
        bool sync = preference.Enabled, monitorFailed = false;
        try
        {
            await thread.Invoke(() =>
            {
                if (Volatile.Read(ref binding) != owner) return;
                try { state.Attach(owner, sync, owner.Disconnected.Token, permit); }
                catch { monitorFailed = !state.Enabled; throw; }
            });
        }
        catch (Exception error)
        {
            if (binding != owner || permit.IsCancellationRequested) return;
            if (monitorFailed) preference.EnableFailed(permit);
            notice($"Clipboard: {error.Message}");
        }
    }

    public void Detach()
    {
        var old = Interlocked.Exchange(ref binding, null);
        if (old == null) return;
        old.Session.UserSessionChanged -= old.UserChanged;
        old.Session.ClipboardChanged -= old.Changed;
        old.Disconnected.Cancel();
        Post(() => { state.Detach(); old.Disconnected.Dispose(); });
    }

    // A source app can list text before it can be read and send no later update. Going to the
    // viewer to paste on the Mac reads that copy again; a copy already handled returns at once.
    public void Activated() => Post(() => state.Reconcile());

    public async Task BeforePaste(CancellationToken ct)
    {
        Task ready = Task.CompletedTask;
        try
        {
            await thread.Invoke(() => ready = state.BeforePaste()).WaitAsync(ct).ConfigureAwait(false);
            await ready.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { notice($"Clipboard: {error.Message}"); }
    }

    public Task SetEnabledAsync(bool value) => preference.SetAsync(value,
        token => thread.Invoke(() => state.Enable(token)), SettleAsync);

    public async Task SettleAsync()
    {
        preference.StopPublishing();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        try { await thread.Invoke(() => state.Settle(ct)).WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        Detach();
        try { await thread.Invoke(() => power?.Dispose()).ConfigureAwait(false); }
        finally { await thread.Stop().ConfigureAwait(false); }
    }

    private sealed class Binding(RfbSession session) : IMacClipboard
    {
        internal RfbSession Session => session;
        internal Action? Changed, UserChanged;
        internal readonly CancellationTokenSource Disconnected = new();
        public Task Monitor(bool enabled, CancellationToken ct) => session.SetAutoPasteboardAsync(enabled, ct).AsTask();
        public Task<ClipboardMessage> Fetch(bool formats, CancellationToken ct) => formats ?
            session.RequestClipboardFormatsAsync(ct) : session.RequestClipboardDataAsync(ct);
        public Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct) => session.PublishClipboardAsync(flavors, resumeMonitoring, ct).AsTask();
    }
}

// Owned by the UI. Revoking this token also stops publications already queued on the STA.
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
