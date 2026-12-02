using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Windows.Clipboard;

internal sealed class WindowsClipboard(nint hwnd) : IWindowsClipboard
{
    private const uint UnicodeText = 13, Dib = 8, DibV5 = 17;
    private readonly uint png = Register("PNG");
    private readonly uint exclude = Register("ExcludeClipboardContentFromMonitorProcessing");
    private readonly uint history = Register("CanIncludeInClipboardHistory");
    private readonly uint cloud = Register("CanUploadToCloudClipboard");

    public uint Sequence => GetClipboardSequenceNumber();

    // A listed format without data is usually one its owner has not rendered yet. Returning null
    // leaves this copy unread, so the next focus change reads it again.
    private sealed class NotRendered : Exception;

    public async Task<WindowsSnapshot?> ReadAsync()
    {
        if (!OpenClipboard(hwnd)) return null;
        string? text;
        byte[]? image, dib;
        uint sequence;
        long pngSize;
        try
        {
            text = ReadText();
            // Reading an image beside text would make Excel render a picture of the cells.
            (image, pngSize, dib) = (null, 0, null);
            if (text == null)
            {
                image = ReadBytes(png, ClipboardFormats.PngLimit, out pngSize);
                dib = pngSize == 0
                    ? ReadBytes(DibV5, Array.MaxLength, out _) ?? ReadBytes(Dib, Array.MaxLength, out _)
                    : null;
            }
            // Delayed rendering during GetClipboardData can increment the sequence.
            sequence = Sequence;
        }
        catch (NotRendered) { return null; }
        finally { CloseClipboard(); }
        if (dib != null) image = await ClipboardImages.DibToPngAsync(dib);
        return new(sequence, text, image, pngSize > ClipboardFormats.PngLimit ? pngSize : 0);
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

    public uint? TryWrite(WindowsContent content)
    {
        uint written;
        if (!OpenClipboard(hwnd)) return null;
        try
        {
            if (!EmptyClipboard()) return null;
            // Publish opt-outs first, before any sensitive payload becomes available.
            if (content.Concealed)
            {
                Put(exclude, []);
                Put(history, new byte[4]);
                Put(cloud, new byte[4]);
            }
            if (content.Text != null) Put(UnicodeText, Encoding.Unicode.GetBytes(content.Text + "\0"));
            if (content.Bitmap is { } bitmap)
            {
                Put(png, bitmap.Png);
                Put(Dib, bitmap.Dib);
            }
            written = Sequence;
        }
        catch (Win32Exception)
        {
            // Never publish an incomplete group of formats.
            EmptyClipboard();
            return null;
        }
        finally { CloseClipboard(); }
        // Closing can synthesize more formats. Avoid consuming a subsequent copy
        // from a different owner if it acquired the clipboard immediately afterward.
        uint closed = Sequence;
        return GetClipboardOwner() == hwnd ? closed : written;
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
