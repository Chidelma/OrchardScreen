using Avalonia.Input.Platform;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Linux.Clipboard;

/// <summary>Two-way text and image clipboard sync for one viewer, through the shared clipboard state. A Linux copy
/// is picked up when the viewer window becomes active, which is when it can be pasted on the Mac.</summary>
internal sealed class LinuxClipboardSync : IAsyncDisposable
{
    private readonly ClipboardWorker worker = new();
    private readonly LinuxClipboard linux;
    private readonly ClipboardState state;
    private readonly Action<string> notice;
    private readonly ClipboardPreference preference;
    private ClipboardBinding? binding;

    // notify and updateMenu post to the viewer's UI thread; neither notices nor rendering wait for it.
    internal LinuxClipboardSync(IClipboard clipboard, bool enabled, Action<string> notify, Action<bool> updateMenu)
    {
        notice = notify;
        preference = new(enabled, updateMenu);
        linux = new(clipboard);
        state = new(linux, image => Task.FromResult(Decode(image)), Post);
        state.Notice += notify;
        linux.RenderRequested = flavor => worker.Invoke(() => state.Render(flavor));
    }

    public bool Enabled => preference.Enabled;

    // Linux has no TIFF decoder here; the Mac adds PNG for screenshots and most image copies.
    private ClipboardBitmap? Decode(PasteboardItem image)
    {
        if (image.Type == PasteboardTypes.Png) return new(image.Data, []);
        notice("Clipboard not synced: the Mac offered this image only as TIFF.");
        return null;
    }

    private async void Post(Action work)
    {
        try { await worker.Invoke(work).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        catch (Exception e) { notice($"Clipboard: {e.Message}"); }
    }

    public async void Attach(RfbSession session)
    {
        Detach();
        var owner = new ClipboardBinding(session);
        Volatile.Write(ref binding, owner);
        owner.Changed = () => Post(() => { if (Volatile.Read(ref binding) == owner) state.MacChanged(); });
        session.ClipboardChanged += owner.Changed;
        var permit = preference.Token;
        bool sync = preference.Enabled, monitorFailed = false;
        try
        {
            await worker.Invoke(() =>
            {
                if (Volatile.Read(ref binding) != owner) return;
                linux.Refresh();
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
        old.Session.ClipboardChanged -= old.Changed;
        old.Disconnected.Cancel();
        Post(() => { state.Detach(); old.Disconnected.Dispose(); });
    }

    /// <summary>The viewer became active: a copy made in another app is read now, and sent if it changed.</summary>
    public void Activated() => Post(() =>
    {
        if (Volatile.Read(ref binding) == null) return;
        if (linux.Refresh()) state.OwnershipLost();
        state.WindowsChanged();
    });

    public Task SetEnabledAsync(bool value) => preference.SetAsync(value,
        token => worker.Invoke(() => state.Enable(token)), SettleAsync);

    /// <summary>Stops publishing and keeps the last Mac copy available to paste after the viewer closes.</summary>
    public async Task SettleAsync()
    {
        preference.StopPublishing();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        try { await worker.Invoke(() => state.Settle(ct)).WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        Detach();
        await worker.Stop().ConfigureAwait(false);
    }
}
