using OrchardScreen.Desktop.Clipboard;

namespace OrchardScreen.Windows.Clipboard;

internal sealed class ClipboardSync : ClipboardSession
{
    private readonly ClipboardThread thread;
    private WindowsClipboard windows = null!;
    private SuspendNotification? power;

    // notify posts to the viewer's DispatcherQueue. Neither notices nor rendering wait for the UI.
    internal ClipboardSync(bool enabled, Action<string> notify, Action<bool> updateMenu, Action<bool> savePreference)
        : base(enabled, notify, updateMenu, savePreference)
    {
        thread = new ClipboardThread(hwnd =>
        {
            windows = new(hwnd);
            State = new(windows, ClipboardImages.FromMacAsync, ClipboardImages.DibToPngAsync, Post);
            State.Notice += notify;
        }, Dispatch);
        Post(() => power = new SuspendNotification(OnSuspend));
    }

    private void OnSuspend()
    {
        // This is the power manager's thread. The STA owns the clipboard; the UI owns neither wait.
        if (!Attached) return;
        try { State.SuspendAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception error) { Notify(ClipboardState.ErrorNotice(error)); }
    }

    private void Dispatch(uint message, uint format)
    {
        try
        {
            switch (message)
            {
                case ClipboardThread.ClipboardUpdate: State.Reconcile(); break;
                case ClipboardThread.RenderFormat: State.Render(windows.Flavor(format)); break;
                case ClipboardThread.RenderAllFormats: State.RenderAll(); break;
                case ClipboardThread.DestroyClipboard: State.OwnershipLost(); break;
            }
        }
        catch (Exception e) { Notify(ClipboardState.ErrorNotice(e)); }
    }

    protected override Task Invoke(Action work) => thread.Invoke(work);

    protected override async Task StopAsync()
    {
        try { await thread.Invoke(() => power?.Dispose()).ConfigureAwait(false); }
        finally { await thread.Stop().ConfigureAwait(false); }
    }
}
