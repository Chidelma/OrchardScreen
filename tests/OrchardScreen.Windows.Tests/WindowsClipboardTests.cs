using System.Runtime.InteropServices;
using OrchardScreen.Windows.Clipboard;
using OrchardScreen.Viewer.Clipboard;
using OrchardScreen.Client;
using System.ComponentModel;

namespace OrchardScreen.Windows.Tests;

public class WindowsClipboardTests
{
    [Fact]
    public void RegisteredPowerCallbackOnlySettlesOnSuspend()
    {
        int calls = 0;
        using var notification = new SuspendNotification(() => calls++);
        notification.OnPowerEvent(0, 4, 0);    // PBT_APMSUSPEND
        notification.OnPowerEvent(0, 18, 0);   // PBT_APMRESUMEAUTOMATIC
        notification.OnPowerEvent(0, 7, 0);    // PBT_APMRESUMESUSPEND
        Assert.Equal(1, calls);
    }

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

            var clipboard = new WindowsClipboard(reader);
            Assert.Null(await clipboard.ReadAsync(clipboard.Sequence));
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

    [Fact]
    public async Task FailedEnableRestoresMenuAndRevokesPublicationPermission()
    {
        bool menu = true; // The toggle was just clicked.
        var preference = new ClipboardPreference(false, value => menu = value);
        CancellationToken permit = default;
        await Assert.ThrowsAsync<IOException>(() => preference.SetAsync(true, token =>
        {
            permit = token;
            return Task.FromException(new IOException("monitoring failed"));
        }, () => Task.CompletedTask));
        Assert.False(menu);
        Assert.False(preference.Enabled);
        Assert.True(permit.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherClipboardWindowSkipsOnlyExcludedCopies(bool text)
    {
        var flavor = text ? ClipboardFlavor.Text : ClipboardFlavor.Png;
        WindowsClipboard first = null!, second = null!;
        var a = new ClipboardThread(h => first = new(h), (_, _) => { });
        var b = new ClipboardThread(h => second = new(h), (_, _) => { });
        try
        {
            foreach (bool concealed in new[] { true, false })
            {
                await a.Invoke(() =>
                {
                    Assert.True(first.Publish(flavor, concealed, first.Sequence));
                    Assert.True(first.RenderAll(flavor, new("test", new([1], [2]))));
                });
                await b.Invoke(() =>
                {
                    Assert.False(second.Owned);
                    Assert.Equal(concealed ? null : flavor == ClipboardFlavor.Text ? PasteboardTypes.Utf8Text : PasteboardTypes.Png, second.Inspect());
                    var read = second.ReadAsync(second.Sequence).GetAwaiter().GetResult();
                    if (concealed) Assert.Null(read); else Assert.NotNull(read);
                });
            }
        }
        finally { await a.Invoke(first.ClearOwned); await a.Stop(); await b.Stop(); }
    }

    private sealed class Picture : IMacClipboard
    {
        public int DataRequests;
        public Task<ClipboardMessage> Fetch(bool formats, CancellationToken ct)
        {
            if (!formats) Interlocked.Increment(ref DataRequests);
            return Task.FromResult(new ClipboardMessage((byte)(formats ? 1 : 0), 0,
                new PasteboardItem[][] { [new(PasteboardTypes.Png, formats ? [] : [1, 2, 3])] }));
        }
        public Task Monitor(bool enabled, CancellationToken ct) => Task.CompletedTask;
        public Task Declare(IReadOnlyList<PasteboardItem> formats, ClipboardDemand demand, CancellationToken ct) => throw new InvalidOperationException();
        public Task Revoke(CancellationToken ct) => throw new InvalidOperationException();
        public Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct) => throw new InvalidOperationException();
    }

    [Fact(Timeout = 15000)]
    public async Task DelayedFormatsRenderOnTheOwnerThreadAndSurviveItsDestruction()
    {
        var ct = TestContext.Current.CancellationToken;
        var picture = new Picture();
        WindowsClipboard windows = null!;
        ClipboardState state = null!;
        int ownerId = 0, renderId = 0, renderAll = 0;
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ClipboardThread? owner = null;
        owner = new ClipboardThread(hwnd =>
        {
            ownerId = Environment.CurrentManagedThreadId;
            windows = new(hwnd);
            state = new(windows, _ => Task.FromResult<ClipboardBitmap?>(new([1, 2, 3],
                PackedDib.FromBgra(1, 1, [0, 0, 0, 255]))), action =>
            {
                _ = owner!.Invoke(() => { action(); published.TrySetResult(); });
            });
        }, (message, format) =>
        {
            if (message == 0x305) { renderId = Environment.CurrentManagedThreadId; state.Render(windows.Flavor(format)); }
            if (message == 0x306) { renderAll++; state.RenderAll(); }
        });
        nint other = 0;
        var reader = new ClipboardThread(h => other = h, (_, _) => { });
        bool stopped = false;
        try
        {
            // Seed an empty clipboard owned by the test window so attach takes the Mac path.
            await owner.Invoke(() =>
            {
                Assert.True(windows.Publish(ClipboardFlavor.None, false, windows.Sequence));
                state.Attach(picture, true, ct);
            });
            await published.Task.WaitAsync(ct);
            await reader.Invoke(() =>
            {
                uint png = RegisterClipboardFormatW("PNG");
                Assert.True(IsClipboardFormatAvailable(png));
                Assert.True(IsClipboardFormatAvailable(8));
                Assert.Equal(0, picture.DataRequests);
                Assert.True(OpenClipboard(other));
                try { Assert.NotEqual(0, GetClipboardData(png)); }
                finally { CloseClipboard(); }
            });
            Assert.Equal(ownerId, renderId);
            Assert.Equal(1, picture.DataRequests);
            await owner.Stop();
            stopped = true;
            Assert.Equal(1, renderAll);
            await reader.Invoke(() =>
            {
                Assert.True(OpenClipboard(other));
                try
                {
                    Assert.NotEqual(0, GetClipboardData(8));
                    Assert.Equal(1, picture.DataRequests);
                    EmptyClipboard();
                }
                finally { CloseClipboard(); }
            });
        }
        finally
        {
            if (!stopped) await owner.Stop();
            await reader.Stop();
        }
    }

    [Fact]
    public async Task ClearIsConditionalOnOwnershipAndDelayedNullChecksLastError()
    {
        WindowsClipboard first = null!, second = null!;
        var a = new ClipboardThread(h => first = new(h), (_, _) => { });
        var b = new ClipboardThread(h => second = new(h), (_, _) => { });
        try
        {
            await a.Invoke(() =>
            {
                Assert.Throws<Win32Exception>(() => WindowsClipboard.Delay(13));
                Assert.True(first.Publish(ClipboardFlavor.Text, false, first.Sequence));
            });
            await b.Invoke(() => Assert.True(second.Publish(ClipboardFlavor.Png, false, second.Sequence)));
            await a.Invoke(first.ClearOwned);
            await b.Invoke(() =>
            {
                Assert.True(second.Owned);
                Assert.True(IsClipboardFormatAvailable(RegisterClipboardFormatW("PNG")));
                second.ClearOwned();
                Assert.False(IsClipboardFormatAvailable(RegisterClipboardFormatW("PNG")));
            });
        }
        finally { await a.Stop(); await b.Stop(); }
    }

    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);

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
