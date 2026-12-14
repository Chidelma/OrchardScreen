using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Clipboard;

/// <summary>One session's pasteboard as the shared clipboard state sees it.</summary>
internal sealed class ClipboardBinding(RfbSession session) : IMacClipboard
{
    internal RfbSession Session => session;
    internal Action? Changed, UserChanged;
    internal readonly CancellationTokenSource Disconnected = new();
    public Task Monitor(bool enabled, CancellationToken ct) => session.SetAutoPasteboardAsync(enabled, ct).AsTask();
    public Task<ClipboardMessage> Fetch(bool formats, CancellationToken ct) => formats ?
        session.RequestClipboardFormatsAsync(ct) : session.RequestClipboardDataAsync(ct);
    public Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct) => session.PublishClipboardAsync(flavors, resumeMonitoring, ct).AsTask();
}
