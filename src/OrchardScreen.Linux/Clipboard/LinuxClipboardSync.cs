using Avalonia.Input.Platform;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Clipboard;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Linux.Clipboard;

/// <summary>Two-way text and image clipboard sync for one viewer, through the shared clipboard state. A Linux copy
/// is picked up when the viewer window becomes active, which is when it can be pasted on the Mac.</summary>
internal sealed class LinuxClipboardSync : ClipboardSession
{
    private readonly ClipboardWorker worker = new();
    private readonly LinuxClipboard linux;

    // notify and updateMenu post to the viewer's UI thread; neither notices nor rendering wait for it.
    internal LinuxClipboardSync(IClipboard clipboard, bool enabled, Action<string> notify, Action<bool> updateMenu,
        Action<bool> savePreference)
        : base(enabled, notify, updateMenu, savePreference)
    {
        linux = new(clipboard);
        // Linux copies are PNG already; only Windows reads DIB bitmaps that need encoding.
        State = new(linux, image => Task.FromResult(Decode(image)), _ => Task.FromResult<byte[]?>(null), Post);
        State.Notice += notify;
        linux.RenderRequested = flavor => worker.Invoke(() => State.Render(flavor));
    }

    // Linux has no TIFF decoder here; the Mac adds PNG for screenshots and most image copies.
    private ClipboardBitmap? Decode(PasteboardItem image)
    {
        if (image.Type == PasteboardTypes.Png) return new(image.Data, []);
        Notify(Strings.ClipboardTiffOnly);
        return null;
    }

    protected override Task Invoke(Action work) => worker.Invoke(work);
    protected override bool RefreshLocal() => linux.Refresh();
    protected override Task StopAsync() => worker.Stop();
}
