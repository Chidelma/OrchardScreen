using System.Text;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Viewer.Tests;

public class ClipboardStateTests
{
    private static PasteboardItem[] Text(string text) => [new(PasteboardTypes.Utf8Text, Encoding.UTF8.GetBytes(text))];

    private sealed class Mac : IMacClipboard
    {
        public IReadOnlyList<PasteboardItem> Items = Text("original");
        public int Fetches;
        public readonly List<IReadOnlyList<PasteboardItem>> Sends = [];
        public Func<Task<IReadOnlyList<PasteboardItem>>>? OnFetch;
        public Func<Task>? OnSend;

        public Task<IReadOnlyList<PasteboardItem>> FetchAsync()
        {
            Fetches++;
            return OnFetch?.Invoke() ?? Task.FromResult(Items);
        }

        public async ValueTask SendAsync(IReadOnlyList<PasteboardItem> items)
        {
            Sends.Add(items);
            if (OnSend != null) await OnSend();
            // Model the Mac adding flavors after receipt.
            Items = [.. items, new(PasteboardTypes.Utf16Text, [0, 65])];
        }
    }

    private sealed class Windows : IWindowsClipboard
    {
        public uint Sequence { get; set; } = 1;
        public string? Text = "local";
        public byte[]? Png;
        public bool Busy;
        public int Reads, WriteAttempts;
        public readonly List<WindowsContent> Writes = [];

        public Task<WindowsSnapshot?> ReadAsync()
        {
            Reads++;
            return Task.FromResult<WindowsSnapshot?>(Busy ? null : new(Sequence, Text, Png));
        }

        public uint? TryWrite(WindowsContent content)
        {
            WriteAttempts++;
            if (Busy) return null;
            Writes.Add(content);
            return ++Sequence;
        }
    }

    private readonly Mac mac = new();
    private readonly Windows windows = new();
    private readonly ClipboardState state;
    private readonly List<string> notices = [];

    public ClipboardStateTests()
    {
        state = new(windows, item => Task.FromResult<ClipboardBitmap?>(new(item.Data, [1])));
        state.Notice += notices.Add;
    }

    private async Task Attach()
    {
        state.Attach(mac);
        await state.Pending;
    }

    [Fact]
    public async Task AttachBaselinesBothSidesAndNotificationsOnlyPushWhileActive()
    {
        await Attach();
        Assert.Equal(1, mac.Fetches);
        state.Activated();
        await state.Pending;
        Assert.Equal(0, windows.Reads);
        state.Deactivated();
        await state.Pending;
        Assert.Empty(windows.Writes);

        windows.Text = "local\r\ntext";
        windows.Png = [1, 2];
        windows.Sequence++;
        state.ClipboardUpdated();
        await state.Pending;
        Assert.Empty(mac.Sends);
        state.Activated();
        await state.Pending;
        var item = Assert.Single(Assert.Single(mac.Sends));
        Assert.Equal(PasteboardTypes.Utf8Text, item.Type);
        Assert.Equal("local\ntext"u8.ToArray(), item.Data);
        Assert.Equal(3, mac.Fetches);

        state.ClipboardUpdated();
        state.Deactivated();
        await state.Pending;
        Assert.Single(mac.Sends);
        Assert.Empty(windows.Writes); // Post-send fetch included the extra UTF-16 flavor.

        state.Activated();
        await state.Pending;
        windows.Sequence++;
        state.ClipboardUpdated();
        await state.Pending;
        Assert.Equal(2, mac.Sends.Count);
    }

    [Fact]
    public async Task PullWritesChangedContentOnceAndNeverEchoesItBack()
    {
        await Attach();
        mac.Items = [.. Text("remote\ncopy"), new(PasteboardTypes.Png, [2]), new(PasteboardTypes.Concealed, [])];
        state.Deactivated();
        state.Activated();
        state.ClipboardUpdated();
        state.Deactivated();
        await state.Pending;
        var content = Assert.Single(windows.Writes);
        Assert.Equal("remote\r\ncopy", content.Text);
        Assert.Null(content.Bitmap);
        Assert.True(content.Concealed);
        Assert.Empty(mac.Sends);
        Assert.Equal(0, windows.Reads);
    }

    [Fact]
    public async Task UnsupportedAndOverLimitCopiesConsumeChangesWithoutClearingEitherSide()
    {
        await Attach();
        windows.Sequence++;
        windows.Text = null;
        state.Activated();
        state.ClipboardUpdated();
        await state.Pending;
        Assert.Equal(1, windows.Reads);
        Assert.Empty(notices);
        windows.Png = new byte[24 << 20];
        windows.Sequence++;
        state.ClipboardUpdated();
        state.ClipboardUpdated();
        await state.Pending;
        Assert.Equal(2, windows.Reads);
        Assert.Empty(mac.Sends);
        Assert.Equal("Clipboard not synced: image is 24 MB (limit 16 MB).", Assert.Single(notices));

        mac.Items = [];
        state.Deactivated();
        await state.Pending;
        mac.Items = [new(PasteboardTypes.Png, windows.Png)];
        state.Deactivated();
        state.Deactivated();
        await state.Pending;
        Assert.Equal(2, notices.Count);
        Assert.Empty(windows.Writes);
    }

    [Fact]
    public async Task DisableIgnoresChangesAndEnableRecordsFreshBaselines()
    {
        state.Enabled = false;
        await Attach();
        state.Activated();
        windows.Sequence++;
        state.ClipboardUpdated();
        state.Deactivated();
        await state.Pending;
        Assert.Equal(0, mac.Fetches);
        Assert.Equal(0, windows.Reads);
        state.Enabled = true;
        await state.Pending;
        state.Enabled = false;
        windows.Sequence++;
        mac.Items = Text("copied while disabled");
        state.Activated();
        state.Deactivated();
        state.Enabled = true;
        state.Activated();
        state.Deactivated();
        await state.Pending;
        Assert.Equal(3, mac.Fetches);
        Assert.Empty(windows.Writes);
        Assert.Empty(mac.Sends);
        Assert.Equal(0, windows.Reads);
    }

    [Fact]
    public async Task BusyClipboardSkipsEachOpenAndRetriesOnlyOnAnotherEvent()
    {
        await Attach();
        windows.Busy = true;
        windows.Sequence++;
        state.Activated();
        await state.Pending;
        Assert.Equal(1, windows.Reads);
        Assert.Empty(mac.Sends);
        windows.Busy = false;
        state.Activated();
        await state.Pending;
        Assert.Equal(2, windows.Reads);
        Assert.Single(mac.Sends);

        windows.Busy = true;
        mac.Items = Text("new remote");
        state.Deactivated();
        await state.Pending;
        Assert.Equal(1, windows.WriteAttempts);
        Assert.Empty(windows.Writes);
        windows.Busy = false;
        state.Deactivated();
        await state.Pending;
        Assert.Equal(2, windows.WriteAttempts);
        Assert.Single(windows.Writes);
    }

    [Fact]
    public async Task MacCopyBetweenPushAndReadBackStillReachesWindows()
    {
        await Attach();
        windows.Sequence++;
        mac.OnFetch = () =>
        {
            mac.OnFetch = null;
            mac.Items = Text("copied on the Mac meanwhile");
            return Task.FromResult(mac.Items);
        };
        state.Activated();
        await state.Pending;
        Assert.Single(mac.Sends);
        state.Deactivated();
        await state.Pending;
        Assert.Equal("copied on the Mac meanwhile", Assert.Single(windows.Writes).Text);
    }

    [Fact]
    public async Task WindowsCopyAfterLeavingOutranksTheLateMacReply()
    {
        await Attach();
        var reply = new TaskCompletionSource<IReadOnlyList<PasteboardItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.OnFetch = () => { mac.OnFetch = null; fetching.SetResult(); return reply.Task; };
        state.Deactivated();
        await fetching.Task;
        windows.Sequence++; // copied in a Windows app while the fetch is in flight
        windows.Text = "newer on Windows";
        mac.Items = Text("from the Mac");
        reply.SetResult(mac.Items);
        await state.Pending;
        Assert.Empty(windows.Writes);
        state.Activated();
        await state.Pending;
        Assert.Equal("newer on Windows"u8.ToArray(), Assert.Single(Assert.Single(mac.Sends)).Data);
        state.Deactivated();
        await state.Pending;
        Assert.Empty(windows.Writes);
    }

    [Fact]
    public async Task PullQueuedDuringSendRunsAfterPostSendBaseline()
    {
        await Attach();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.OnSend = () => { entered.SetResult(); return release.Task; };
        windows.Sequence++;
        state.Activated();
        await entered.Task;
        state.Deactivated();
        Assert.Equal(1, mac.Fetches);
        release.SetResult();
        await state.Pending;
        Assert.Equal(3, mac.Fetches);
        Assert.Empty(windows.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachOrDisableDiscardsQueuedWorkAndLateReplies(bool disable)
    {
        await Attach();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<IReadOnlyList<PasteboardItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.OnFetch = () => { entered.SetResult(); return reply.Task; };
        state.Deactivated();
        await entered.Task;
        windows.Sequence++;
        state.Activated();
        state.ClipboardUpdated();
        var next = new Mac();
        if (disable)
        {
            state.Enabled = false;
            state.Attach(next);
            state.Enabled = true;
        }
        else
        {
            state.Detach();
            state.Attach(next);
        }
        await state.Pending; // Reconnect does not wait for the abandoned fetch.
        reply.SetResult(Text("stale"));
        state.Deactivated();
        await state.Pending;
        Assert.Equal(2, next.Fetches);
        Assert.Equal(2, mac.Fetches);
        Assert.Equal(0, windows.Reads);
        Assert.Empty(windows.Writes);
        Assert.Empty(mac.Sends);
    }

    [Fact]
    public async Task DetachDuringSendNeverFetchesFromOldSessionAgain()
    {
        await Attach();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.OnSend = () => { entered.SetResult(); return release.Task; };
        windows.Sequence++;
        state.Activated();
        await entered.Task;
        state.Deactivated();
        state.Detach();
        release.SetResult();
        await state.Pending;
        Assert.Equal(1, mac.Fetches);
        Assert.Empty(windows.Writes);
    }

    [Fact]
    public async Task DisconnectedSessionIsSilentAndNextSessionStillWorks()
    {
        await Attach();
        mac.OnFetch = () => throw new ObjectDisposedException("session");
        state.Deactivated();
        await state.Pending;
        mac.OnSend = () => throw new IOException();
        windows.Sequence++;
        state.Activated();
        await state.Pending;
        var next = new Mac();
        state.Attach(next);
        await state.Pending;
        next.Items = Text("reconnected");
        state.Deactivated();
        await state.Pending;
        Assert.Equal("reconnected", Assert.Single(windows.Writes).Text);
        Assert.Empty(notices);
    }
}
