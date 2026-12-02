using System.Runtime.InteropServices;
using OrchardScreen.Windows.Clipboard;

namespace OrchardScreen.Windows.Tests;

public class WindowsClipboardTests
{
    [Theory]
    [InlineData("PNG")]
    [InlineData(null)] // CF_UNICODETEXT
    public async Task AFormatItsOwnerHasNotRenderedLeavesTheCopyForTheNextRead(string? format)
    {
        nint owner = MessageWindow(), reader = MessageWindow();
        try
        {
            Assert.True(OpenClipboard(owner));
            try
            {
                EmptyClipboard();
                // Delayed rendering: the owner never answers WM_RENDERFORMAT, as when it is still busy writing.
                SetClipboardData(format is null ? 13 : RegisterClipboardFormatW(format), 0);
            }
            finally { CloseClipboard(); }

            Assert.Null(await new WindowsClipboard(reader).ReadAsync());
        }
        finally
        {
            if (OpenClipboard(owner))
            {
                EmptyClipboard();
                CloseClipboard();
            }
            DestroyWindow(owner);
            DestroyWindow(reader);
        }
    }

    private static nint MessageWindow()
    {
        nint hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0); // HWND_MESSAGE
        Assert.NotEqual(0, hwnd);
        return hwnd;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
}
