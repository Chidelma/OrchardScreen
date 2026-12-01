using System.ComponentModel;
using System.Runtime.InteropServices;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Windows.Clipboard;

// Construct, call and dispose on the viewer's UI thread.
internal sealed class ClipboardSync : IDisposable
{
    private const uint ClipboardUpdate = 0x031d;
    private const nuint SubclassId = 0x434c4950; // CLIP
    private readonly nint window;
    private readonly ClipboardState state;
    private readonly SubclassProc subclass;
    private bool disposed;

    public ClipboardSync(nint hwnd)
    {
        window = hwnd;
        state = new(new WindowsClipboard(hwnd), ClipboardImages.FromMacAsync);
        subclass = WindowProc;
        if (!SetWindowSubclass(hwnd, subclass, SubclassId, 0)) throw new Win32Exception();
        if (!AddClipboardFormatListener(hwnd))
        {
            var error = new Win32Exception();
            RemoveWindowSubclass(hwnd, subclass, SubclassId);
            throw error;
        }
    }

    public bool Enabled { get => state.Enabled; set => state.Enabled = value; }
    public void Attach(RfbSession session)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        state.Attach(new MacClipboard(session));
    }
    public void Detach() => state.Detach();
    public void Activated() => state.Activated();
    public void Deactivated() => state.Deactivated();
    public event Action<string>? Notice { add => state.Notice += value; remove => state.Notice -= value; }

    private nint WindowProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data)
    {
        if (msg == ClipboardUpdate) state.ClipboardUpdated();
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Detach();
        RemoveClipboardFormatListener(window);
        RemoveWindowSubclass(window, subclass, SubclassId);
    }

    private sealed class MacClipboard(RfbSession session) : IMacClipboard
    {
        public Task<IReadOnlyList<PasteboardItem>> FetchAsync() => session.FetchClipboardAsync();
        public ValueTask SendAsync(IReadOnlyList<PasteboardItem> items) => session.SendClipboardAsync(items);
    }

    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wp, nint lp);
    [DllImport("user32", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
}
