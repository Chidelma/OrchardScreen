using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OrchardScreen.Windows.Clipboard;

// A message-only window keeps delayed rendering independent of the viewer window and its keyboard hook.
internal sealed class ClipboardThread
{
    internal const uint ClipboardUpdate = 0x031d, RenderFormat = 0x305, RenderAllFormats = 0x306, DestroyClipboard = 0x307;
    private const uint Work = 0x8001;
    private readonly Lock gate = new();
    private readonly Queue<(Action Work, TaskCompletionSource Done)> queue = new();
    private bool stopping;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private nint window;
    private readonly SubclassProc proc;
    private readonly Action<uint, uint> dispatch;

    internal ClipboardThread(Action<nint> initialize, Action<uint, uint> dispatch)
    {
        this.dispatch = dispatch;
        proc = WindowProc;
        var thread = new Thread(() => Loop(initialize)) { Name = "Clipboard", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Loop(Action<nint> initialize)
    {
        try
        {
            var hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
            if (hwnd == 0) throw new Win32Exception();
            try
            {
                if (!SetWindowSubclass(hwnd, proc, 1, 0) || !AddClipboardFormatListener(hwnd)) throw new Win32Exception();
                initialize(hwnd);
                lock (gate)
                {
                    window = hwnd;
                    foreach (var _ in queue) Wake();
                }
                while (true)
                {
                    int result = GetMessageW(out var message, 0, 0, 0);
                    if (result == -1) throw new Win32Exception();
                    if (result == 0) break;
                    DispatchMessageW(ref message);
                }
            }
            finally
            {
                RemoveClipboardFormatListener(hwnd);
                DestroyWindow(hwnd); // WM_RENDERALLFORMATS runs before destruction completes.
            }
            ended.SetResult();
        }
        catch (Exception error) { ended.TrySetException(error); }
        finally
        {
            lock (gate)
            {
                window = 0;
                stopping = true;
                while (queue.TryDequeue(out var pending))
                    pending.Done.TrySetException(new ObjectDisposedException(nameof(ClipboardThread)));
            }
        }
    }

    internal Task Invoke(Action action)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            return Enqueue(action);
        }
    }

    private Task Enqueue(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (window != 0) Wake();
        queue.Enqueue((action, done));
        return done.Task;
    }

    private void Wake()
    {
        if (!PostMessageW(window, Work, 0, 0)) throw new Win32Exception();
    }

    internal Task Stop()
    {
        lock (gate)
        {
            if (!stopping)
            {
                stopping = true;
                Enqueue(() => PostQuitMessage(0));
            }
            return ended.Task;
        }
    }

    private nint WindowProc(nint hwnd, uint message, nuint wp, nint lp, nuint id, nuint data)
    {
        if (message == Work)
        {
            (Action Work, TaskCompletionSource Done) pending;
            lock (gate) if (!queue.TryDequeue(out pending)) return 0;
            try { pending.Work(); pending.Done.SetResult(); }
            catch (Exception error) { pending.Done.SetException(error); }
            return 0;
        }
        if (message is ClipboardUpdate or RenderFormat or RenderAllFormats or DestroyClipboard)
        {
            dispatch(message, (uint)wp);
            return 0;
        }
        return DefSubclassProc(hwnd, message, wp, lp);
    }

    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data);
    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Window; public uint Id; public nuint W; public nint L; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wp, nint lp);
    [DllImport("user32", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32", SetLastError = true)] private static extern int GetMessageW(out Message msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32", SetLastError = true)] private static extern bool PostMessageW(nint hwnd, uint msg, nuint wp, nint lp);
    [DllImport("user32")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
}
