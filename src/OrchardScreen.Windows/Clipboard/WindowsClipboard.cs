using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Windows.Clipboard;

internal sealed class WindowsClipboard(nint hwnd) : IWindowsClipboard
{
    private const uint UnicodeText = 13, Dib = 8, DibV5 = 17, FileDrop = 15;
    private readonly uint png = Register("PNG");
    private readonly uint exclude = Register("ExcludeClipboardContentFromMonitorProcessing");
    private readonly uint historyItem = Register("ClipboardHistoryItemId");
    private readonly uint history = Register("CanIncludeInClipboardHistory");
    private readonly uint cloud = Register("CanUploadToCloudClipboard");

    public uint Sequence => GetClipboardSequenceNumber();

    public bool Owned => GetClipboardOwner() == hwnd;
    public ClipboardFlavor Flavor(uint format) => format == UnicodeText ? ClipboardFlavor.Text :
        format == png ? ClipboardFlavor.Png : format == Dib ? ClipboardFlavor.Dib : ClipboardFlavor.None;

    private sealed class NotRendered : Exception;

    // Classify and copy the native bytes under the same OpenClipboard lock.
    public WindowsSnapshot? Read(uint expectedSequence)
    {
        if (!OpenClipboard(hwnd)) return null;
        try
        {
            if (Sequence != expectedSequence || Owned) return null;
            var snapshot = Snapshot(expectedSequence);
            // A delayed owner can render during GetClipboardData and advance the sequence.
            return Sequence == expectedSequence ? snapshot : null;
        }
        catch (NotRendered) { return null; }
        finally { CloseClipboard(); }
    }

    private WindowsSnapshot? Snapshot(uint sequence)
    {
        if (IsClipboardFormatAvailable(exclude) && !IsClipboardFormatAvailable(historyItem))
            return new(sequence, ClipboardClass.Secret);
        // Reading a picture beside text would make Excel render an image of the cells.
        if (IsClipboardFormatAvailable(UnicodeText))
            return ReadText() is { } text ? new(sequence, ClipboardClass.Text, Text: text) : null;
        uint format = IsClipboardFormatAvailable(png) ? png : IsClipboardFormatAvailable(DibV5) ? DibV5 : Dib;
        if (IsClipboardFormatAvailable(format))
        {
            bool isPng = format == png;
            var bytes = ReadBytes(format, isPng ? ClipboardFormats.PngLimit : Array.MaxLength, out long size);
            if (isPng && size > ClipboardFormats.PngLimit)
                return new(sequence, ClipboardClass.Image, OversizedPngBytes: size);
            if (bytes == null) return null;
            return isPng ? new(sequence, ClipboardClass.Image, Png: bytes) : new(sequence, ClipboardClass.Image, Dib: bytes);
        }
        return IsClipboardFormatAvailable(FileDrop) ? new(sequence, ClipboardClass.Unsupported) : new(sequence, ClipboardClass.Empty);
    }

    private static unsafe string? ReadText()
    {
        nint handle = Data(UnicodeText);
        if (handle == 0) return null;
        nint address = GlobalLock(handle);
        if (address == 0) throw new NotRendered();
        try
        {
            var chars = new ReadOnlySpan<char>((void*)address, checked((int)(GlobalSize(handle) / 2)));
            int end = chars.IndexOf('\0');
            return new string(end < 0 ? chars : chars[..end]);
        }
        finally { GlobalUnlock(handle); }
    }

    private static byte[]? ReadBytes(uint format, int limit, out long size)
    {
        nint handle = Data(format);
        size = handle == 0 ? 0 : (long)GlobalSize(handle);
        if (size == 0 || size > limit) return null;
        nint address = GlobalLock(handle);
        if (address == 0) throw new NotRendered();
        try
        {
            var data = new byte[(int)size];
            Marshal.Copy(address, data, 0, data.Length);
            return data;
        }
        finally { GlobalUnlock(handle); }
    }

    /// <summary>The format's data, or 0 when the clipboard does not list it.</summary>
    private static nint Data(uint format)
    {
        nint handle = GetClipboardData(format);
        return handle != 0 || !IsClipboardFormatAvailable(format) ? handle : throw new NotRendered();
    }

    public bool Publish(ClipboardFlavor formats, bool concealed, uint expectedSequence)
    {
        if (!OpenClipboard(hwnd)) return false;
        try
        {
            if (Sequence != expectedSequence || !EmptyClipboard()) return false;
            if (concealed)
            {
                // The exclude format is presence-only. A zero-byte movable HGLOBAL is discarded.
                Put(exclude, [0]);
                Put(history, new byte[4]);
                Put(cloud, new byte[4]);
            }
            if (formats.HasFlag(ClipboardFlavor.Text)) Delay(UnicodeText);
            if (formats.HasFlag(ClipboardFlavor.Png)) Delay(png);
            if (formats.HasFlag(ClipboardFlavor.Dib)) Delay(Dib);
            return true;
        }
        catch (Win32Exception) { EmptyClipboard(); return false; }
        finally { CloseClipboard(); }
    }

    internal static void Delay(uint format)
    {
        // The NULL handle is also the success return for delayed formats. SetLastError=true
        // clears the native last error before the call and preserves the result on return.
        Marshal.SetLastPInvokeError(0);
        SetClipboardData(format, 0);
        int error = Marshal.GetLastPInvokeError();
        if (error != 0) throw new Win32Exception(error);
    }

    // WM_RENDERFORMAT is sent with the requesting process already holding the clipboard.
    public bool Render(ClipboardFlavor format, WindowsContent content)
    {
        if (!Owned) return false;
        switch (format)
        {
            case ClipboardFlavor.Text when content.Text != null:
                Put(UnicodeText, Encoding.Unicode.GetBytes(content.Text + "\0")); break;
            case ClipboardFlavor.Png when content.Bitmap != null: Put(png, content.Bitmap.Png); break;
            case ClipboardFlavor.Dib when content.Bitmap != null: Put(Dib, content.Bitmap.Dib); break;
            default: return false;
        }
        return true;
    }

    public bool RenderAll(ClipboardFlavor formats, WindowsContent content)
    {
        if (!OpenClipboard(hwnd)) return false;
        try
        {
            if (!Owned) return false;
            foreach (var format in new[] { ClipboardFlavor.Text, ClipboardFlavor.Png, ClipboardFlavor.Dib })
                if ((formats & format) != 0 && !Render(format, content)) return false;
            return true;
        }
        finally { CloseClipboard(); }
    }

    public void ClearOwned()
    {
        if (!OpenClipboard(hwnd)) return;
        try { if (Owned) EmptyClipboard(); }
        finally { CloseClipboard(); }
    }

    private static void Put(uint format, byte[] bytes)
    {
        nint handle = GlobalAlloc(0x42, (nuint)bytes.Length); // GMEM_MOVEABLE | GMEM_ZEROINIT
        if (handle == 0) throw new Win32Exception();
        try
        {
            if (bytes.Length != 0)
            {
                nint address = GlobalLock(handle);
                if (address == 0) throw new Win32Exception();
                try { Marshal.Copy(bytes, 0, address, bytes.Length); }
                finally { GlobalUnlock(handle); }
            }
            if (SetClipboardData(format, handle) == 0) throw new Win32Exception();
            handle = 0; // Ownership transferred to the clipboard.
        }
        finally { if (handle != 0) GlobalFree(handle); }
    }

    private static uint Register(string name)
    {
        uint format = RegisterClipboardFormatW(name);
        return format != 0 ? format : throw new Win32Exception();
    }

    [DllImport("user32")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32")] private static extern nint GetClipboardOwner();
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint handle);
}
