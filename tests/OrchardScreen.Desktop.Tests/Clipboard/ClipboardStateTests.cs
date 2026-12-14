using System.Threading.Channels;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Clipboard;

namespace OrchardScreen.Desktop.Tests;

public class ClipboardStateTests
{
    private static ClipboardMessage Board(bool formats, params PasteboardItem[] items) => new((byte)(formats ? 1 : 0), 0, [items]);

    private sealed class Mac : IMacClipboard
    {
        public readonly List<bool> Monitoring = [];
        public readonly List<IReadOnlyList<PasteboardItem>> Boards = [];
        public readonly Queue<Task<ClipboardMessage>> Formats = new();
        public Task<ClipboardMessage> Data = Task.FromResult(Board(false, new PasteboardItem(PasteboardTypes.Png, [1])));
        public readonly TaskCompletionSource DataFetchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FormatRequests, DataRequests;
        public bool RejectData, RejectMonitor;
        public Task? WriteGate;
        public Task? PendingStop;
        public Task Monitor(bool enable, CancellationToken ct)
        {
            if (RejectMonitor) throw new IOException("monitor write failed");
            Monitoring.Add(enable);
            return enable ? Task.CompletedTask : PendingStop ?? Task.CompletedTask;
        }
        public Task<ClipboardMessage> Fetch(bool formats, CancellationToken ct)
        {
            if (!formats)
            {
                DataRequests++;
                DataFetchStarted.TrySetResult();
                return Data.WaitAsync(ct);
            }
            FormatRequests++;
            return Formats.TryDequeue(out var next) ? next :
                Task.FromResult(Board(true, new PasteboardItem(PasteboardTypes.Png, []), new(PasteboardTypes.Concealed, [])));
        }
        public async Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct)
        {
            Assert.True(resumeMonitoring);
            if (WriteGate != null) await WriteGate.WaitAsync(ct);
            if (RejectData) throw new IOException("write failed");
            Boards.Add(flavors);
        }
    }

    private sealed class Windows : ILocalClipboard
    {
        public uint Sequence { get; set; } = 1;
        public bool Owned { get; set; } = true;
        public ClipboardClass Kind = ClipboardClass.Text;
        public long Oversized;
        public string Text = "hello";
        internal static readonly byte[] Image = [0x89, 0x50];
        public bool Busy, Concealed, RejectPublish;
        public int Reads, Clears;
        public ClipboardFlavor Published, Rendered;
        public LocalSnapshot? Read(uint expectedSequence)
        {
            Assert.Equal(Sequence, expectedSequence);
            Reads++;
            if (Busy) return null;
            return Kind switch
            {
                ClipboardClass.Text => new(Sequence, Kind, Text: Text),
                ClipboardClass.Image when Oversized != 0 => new(Sequence, Kind, OversizedPngBytes: Oversized),
                ClipboardClass.Image => new(Sequence, Kind, Png: Image),
                _ => new(Sequence, Kind)
            };
        }
        public bool Publish(ClipboardFlavor formats, bool concealed, uint expected)
        {
            Assert.Equal(Sequence, expected);
            if (RejectPublish) return false;
            (Owned, Published, Concealed) = (true, formats, concealed);
            Sequence++;
            return true;
        }
        public bool Render(ClipboardFlavor format, LocalContent content)
        {
            Assert.NotNull(content.Bitmap);
            Rendered |= format;
            return true;
        }
        public bool RenderAll(ClipboardFlavor formats, LocalContent content) => Render(formats, content);
        public void ClearOwned() { if (Owned) { Clears++; Published = 0; } }
    }

    private sealed class QueuedClipboard : ClipboardSession
    {
        private readonly Queue<(Action Work, TaskCompletionSource Done)> pending = [];
        public int Reads { get; private set; }
        public List<string> Notices { get; }

        public QueuedClipboard(ClipboardState state, List<string> notices) : base(true, notices.Add, _ => { }, _ => { })
        {
            State = state;
            Notices = notices;
        }

        protected override bool RefreshLocal() { Reads++; return false; }
        protected override Task Invoke(Action work)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Enqueue((work, done));
            return done.Task;
        }

        public void Drain()
        {
            while (pending.TryDequeue(out var item))
            {
                item.Work();
                item.Done.SetResult();
            }
        }

        protected override Task StopAsync() { Drain(); return Task.CompletedTask; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AQueuedAttachmentCannotReadTheClipboardAfterDisableOrDetach(bool disable)
    {
        await using var session = new RfbSession(new("host", "user"));
        await using var worker = new QueuedClipboard(state, []);
        worker.Attach(session);
        worker.Activated();
        var paste = worker.BeforePaste(TestContext.Current.CancellationToken);
        Task off = Task.CompletedTask;
        if (disable)
        {
            off = worker.ToggleCommand.ExecuteAsync(null);
            Assert.False(worker.ToggleCommand.CanExecute(null));
        }
        else worker.Detach();

        worker.Drain();
        await Task.WhenAll(off, paste);
        Assert.True(worker.ToggleCommand.CanExecute(null));
        Assert.Equal(0, worker.Reads);
        Assert.False(state.Enabled);
        Assert.Empty(worker.Notices);
    }

    private readonly Mac mac = new();
    private readonly Windows win = new();
    private readonly ClipboardState state;
    private readonly Channel<Action> posted = Channel.CreateUnbounded<Action>();
    private Action<CancellationTokenSource, TimeSpan>? nextDeadline;
    public ClipboardStateTests() => state = new(win, image => Task.FromResult<ClipboardBitmap?>(new(image.Data, [2])),
        _ => throw new InvalidOperationException(), action => posted.Writer.TryWrite(action), (source, due) => Interlocked.Exchange(ref nextDeadline, null)?.Invoke(source, due));

    // Observe the real requested budget and let the test choose when the timer fires.
    private async Task<CancellationTokenSource> NextDeadline(int seconds = 5)
    {
        var armed = new TaskCompletionSource<(CancellationTokenSource Source, TimeSpan Due)>(TaskCreationOptions.RunContinuationsAsynchronously);
        nextDeadline = (source, due) => armed.SetResult((source, due));
        var timer = await armed.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(seconds), timer.Due);
        return timer.Source;
    }

    private void Attach(bool enabled = true) => state.Attach(mac, enabled, TestContext.Current.CancellationToken);
    private async Task Dispatch(CancellationToken ct) => (await posted.Reader.ReadAsync(ct))();

    [Fact(Timeout = 5000)]
    public async Task LateDataServesTheNextRenderWithOneFetch()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        var data = mac.Data;
        var pending = new TaskCompletionSource<ClipboardMessage>();
        mac.Data = pending.Task;
        var ct = TestContext.Current.CancellationToken;
        var timer = NextDeadline();
        var render = Task.Run(() => state.Render(ClipboardFlavor.Png), ct);
        await mac.DataFetchStarted.Task.WaitAsync(ct);
        (await timer.WaitAsync(ct)).Cancel();
        await render.WaitAsync(ct);
        Assert.Equal(ClipboardFlavor.None, win.Rendered);
        pending.SetResult(await data);
        state.Render(ClipboardFlavor.Dib);
        Assert.Equal(ClipboardFlavor.Dib, win.Rendered);
        Assert.Equal(1, mac.DataRequests);
    }

    [Fact]
    public async Task AttachPublishesDelayedFormatsAndIgnoresItsOwnUpdates()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(ClipboardFlavor.Png | ClipboardFlavor.Dib, win.Published);
        Assert.True(win.Concealed);
        state.Reconcile();
        Assert.Empty(mac.Boards);
        Assert.Equal(0, mac.DataRequests);
        mac.Formats.Enqueue(Task.FromResult(Board(true, new PasteboardItem("unsupported", []))));
        state.MacChanged();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(1, win.Clears);
    }

    [Fact]
    public async Task ChangesDuringAnOutstandingRequestGetOneFollowup()
    {
        Attach();
        state.MacChanged();
        state.MacChanged();
        Assert.Equal(1, mac.FormatRequests);
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(ClipboardFlavor.None, win.Published);
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(2, mac.FormatRequests);
        Assert.True(win.Owned);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewWindowsCopyWinsEvenBeforeItsListenerMessage(bool notified)
    {
        Attach();
        win.Sequence++;
        win.Owned = false;
        win.Kind = ClipboardClass.Text;
        if (notified) state.Reconcile();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.False(win.Owned);
    }

    [Fact]
    public async Task PngAndDibRenderFromOneFetch()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        state.Render(ClipboardFlavor.Png);
        state.Render(ClipboardFlavor.Dib);
        Assert.Equal(win.Published, win.Rendered);
        Assert.Equal(1, mac.DataRequests);
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderStopsOnTimeoutOrDisconnect(bool disconnect)
    {
        using var lifetime = new CancellationTokenSource();
        state.Attach(mac, true, lifetime.Token);
        await Dispatch(TestContext.Current.CancellationToken);
        mac.Data = new TaskCompletionSource<ClipboardMessage>().Task;
        var ct = TestContext.Current.CancellationToken;
        var timer = NextDeadline();
        var render = Task.Run(() => state.Render(ClipboardFlavor.Png), ct);
        await mac.DataFetchStarted.Task.WaitAsync(ct);
        if (disconnect) lifetime.Cancel(); else (await timer.WaitAsync(ct)).Cancel();
        await render.WaitAsync(ct);
        Assert.Equal(ClipboardFlavor.None, win.Rendered);
        state.Detach();
        Assert.Equal(1, win.Clears);
    }

    [Fact]
    public async Task SuspendRendersEveryMacFormatAndContinuesToObserveMacChanges()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        state.Render(ClipboardFlavor.Png);
        var settle = state.SuspendAsync(TestContext.Current.CancellationToken);
        await Dispatch(TestContext.Current.CancellationToken);
        await settle;
        Assert.Equal(win.Published, win.Rendered);
        Assert.Equal(1, mac.DataRequests);
        Assert.Equal([true], mac.Monitoring);
        state.MacChanged();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(2, mac.FormatRequests);
    }

    [Fact(Timeout = 5000)]
    public async Task TimedOutSuspendLeavesMacFormatsAvailableForALaterPaste()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        var data = mac.Data;
        var pending = new TaskCompletionSource<ClipboardMessage>();
        mac.Data = pending.Task;
        using var deadline = new CancellationTokenSource();
        var suspend = state.SuspendAsync(deadline.Token);
        var ct = TestContext.Current.CancellationToken;
        var rendering = Task.Run(() => Dispatch(ct), ct);
        await mac.DataFetchStarted.Task.WaitAsync(ct);
        deadline.Cancel();
        await rendering.WaitAsync(ct);
        await suspend;
        Assert.Equal(ClipboardFlavor.None, win.Rendered);
        pending.SetResult(await data);
        state.Render(ClipboardFlavor.Png);
        Assert.Equal(ClipboardFlavor.Png, win.Rendered);
        Assert.Equal([true], mac.Monitoring);
    }

    [Fact(Timeout = 5000)]
    public async Task SettlementSharesOneDeadlineWithRenderAndDisable()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        mac.Data = new TaskCompletionSource<ClipboardMessage>().Task;
        var ct = TestContext.Current.CancellationToken;
        var timer = NextDeadline();
        var settle = Task.Run(() => state.Settle(ct), ct);
        await mac.DataFetchStarted.Task.WaitAsync(ct);
        (await timer.WaitAsync(ct)).Cancel();
        await settle.WaitAsync(ct);
        Assert.Equal([true, false], mac.Monitoring);
        Assert.Equal(1, win.Clears);
    }

    [Fact]
    public async Task NewlyConcealedDataCannotRenderIntoAPublicDeclaration()
    {
        mac.Formats.Enqueue(Task.FromResult(Board(true, new PasteboardItem(PasteboardTypes.Png, []))));
        mac.Data = Task.FromResult(Board(false, new PasteboardItem(PasteboardTypes.Png, [1]), new(PasteboardTypes.Concealed, [])));
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.False(win.Concealed);
        state.Render(ClipboardFlavor.Png);
        Assert.Equal(ClipboardFlavor.None, win.Rendered);
        state.Detach();
        Assert.Equal(1, win.Clears);
    }

    [Fact]
    public async Task DisconnectFlushesTheRemainingCachedFormat()
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        state.Render(ClipboardFlavor.Dib);
        state.Detach();
        Assert.Equal(win.Published, win.Rendered);
        Assert.Equal(1, mac.DataRequests);
        Assert.Equal(0, win.Clears);
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyPushesDataAndRecognizesItsEcho(bool image)
    {
        win.Owned = false;
        win.Kind = image ? ClipboardClass.Image : ClipboardClass.Text;
        win.Text = "new\r\ntext";
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        var sent = Assert.Single(mac.Boards);
        Assert.Equal(image ? Windows.Image : "new\ntext"u8.ToArray(), sent[0].Data);
        Assert.Equal(image ? PasteboardTypes.Png : PasteboardTypes.Utf8Text, sent[0].Type);
        Assert.Equal(new byte[] { 1 }, sent[1].Data);
        mac.Formats.Enqueue(Task.FromResult(Board(true, sent[1] with { Data = [] })));
        state.MacChanged();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.False(win.Owned);
        Assert.Equal(Origin.Local, state.Origin);
        state.Reconcile();
        Assert.Equal(1, win.Reads);
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActivationAfterFailedReadOrWritePushesSameSequence(bool failedRead)
    {
        win.Owned = false;
        win.Busy = failedRead;
        mac.RejectData = !failedRead;
        Attach();
        if (!failedRead) await Dispatch(TestContext.Current.CancellationToken);
        Assert.Empty(mac.Boards);
        win.Busy = mac.RejectData = false;
        state.Reconcile();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Single(mac.Boards);
        state.Reconcile();
        Assert.Equal(2, win.Reads);
    }

    [Fact(Timeout = 5000)]
    public async Task MacCopyAfterAFailedWindowsReadWins()
    {
        win.Owned = false;
        win.Busy = true;
        Attach();
        Assert.Empty(mac.Boards);
        state.MacChanged();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(Origin.Mac, state.Origin);
        Assert.True(win.Owned);
        win.Busy = false;
        state.Reconcile();
        Assert.Empty(mac.Boards);
    }

    [Fact(Timeout = 5000)]
    public async Task MacCopyDuringAFailedPushStillReachesWindows()
    {
        win.Owned = false;
        mac.RejectData = true;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.WriteGate = gate.Task;
        Attach();
        state.MacChanged();
        Assert.Equal(0, mac.FormatRequests);
        gate.SetResult();
        await Dispatch(TestContext.Current.CancellationToken);
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(1, mac.FormatRequests);
        Assert.Equal(Origin.Mac, state.Origin);
    }

    [Fact(Timeout = 5000)]
    public async Task MacCopySupersedesAPendingWindowsCopyEvenWhenWindowsIsBusy()
    {
        win.Owned = false;
        win.Busy = win.RejectPublish = true;
        Attach();
        state.MacChanged();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.False(win.Owned);
        win.Busy = false;
        state.Reconcile();
        Assert.Equal(1, win.Reads);
    }

    [Fact(Timeout = 5000)]
    public async Task DeferredMacChangeKeepsTheWindowsSequenceItArrivedWith()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.WriteGate = gate.Task;
        mac.RejectData = true;
        win.Owned = false;
        Attach();
        state.MacChanged();
        win.Sequence++;
        win.Busy = true;
        gate.SetResult();
        await Dispatch(ct);
        await Dispatch(ct);
        Assert.Equal(1, mac.FormatRequests);
        Assert.False(win.Owned);
    }

    [Fact(Timeout = 5000)]
    public async Task PushThatReachedTheMacSurvivesADetachBeforeItsCompletion()
    {
        var ct = TestContext.Current.CancellationToken;
        win.Owned = false;
        Attach();
        await posted.Reader.WaitToReadAsync(ct);
        state.Detach();
        Attach();
        await Dispatch(ct);
        Assert.Single(mac.Boards);
        Assert.Equal(1, mac.FormatRequests);
    }

    [Fact(Timeout = 5000)]
    public async Task EchoOfAPushInterruptedByASessionChangeIsStillRecognized()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.WriteGate = gate.Task;
        win.Owned = false;
        Attach();
        state.UserSessionChanged();
        gate.SetResult();
        await Dispatch(ct);
        var sent = Assert.Single(mac.Boards);
        mac.Formats.Enqueue(Task.FromResult(Board(true, sent[1] with { Data = [] })));
        state.MacChanged();
        await Dispatch(ct);
        Assert.False(win.Owned);
        Assert.Equal(Origin.Local, state.Origin);
    }

    [Fact(Timeout = 5000)]
    public async Task PasteWhileAFailedPushAwaitsCompletionTriesAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        mac.RejectData = true;
        win.Owned = false;
        Attach();
        await posted.Reader.WaitToReadAsync(ct);
        mac.RejectData = false;
        var paste = state.BeforePaste();
        await Dispatch(ct);
        await Dispatch(ct);
        await paste;
        Assert.Single(mac.Boards);
    }

    [Fact(Timeout = 5000)]
    public async Task BurstCoalescesToLatestCopyAndPasteWaitsForBothPushes()
    {
        win.Owned = false;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.WriteGate = gate.Task;
        Attach();
        for (int i = 1; i <= 5; i++)
        {
            win.Sequence++;
            win.Text = $"copy {i}";
            state.Reconcile();
        }
        var paste = state.BeforePaste();
        Assert.False(paste.IsCompleted);
        gate.SetResult();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.False(paste.IsCompleted);
        await Dispatch(TestContext.Current.CancellationToken);
        await paste;
        Assert.Equal(2, win.Reads);
        Assert.Equal(2, mac.Boards.Count);
        Assert.Equal("copy 5"u8.ToArray(), mac.Boards[^1][0].Data);
    }

    [Theory(Timeout = 5000)]
    [InlineData("Secret", null)]
    [InlineData("Empty", null)]
    [InlineData("Unsupported", "Clipboard not synced: files can't be copied — drag them into the viewer instead.")]
    [InlineData("Image", "Clipboard not synced: image is 25 MB (limit 24 MB).")]
    [InlineData("Text", null)]
    public async Task ForeignCopyReplacesMacContentWithEmptyBoard(string kind, string? expectedNotice)
    {
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(Origin.Mac, state.Origin);
        string? notice = null;
        state.Notice += n => notice = n;
        win.Owned = false;
        win.Sequence++;
        win.Kind = Enum.Parse<ClipboardClass>(kind);
        win.Text = "";
        win.Oversized = 25 << 20;
        state.Reconcile();
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Empty(Assert.Single(mac.Boards));
        Assert.Equal(expectedNotice, notice);
        state.Reconcile();
        Assert.Equal(1, win.Reads);
    }

    [Fact(Timeout = 5000)]
    public async Task ReconnectRefreshesMacAndSessionChangeInvalidatesWindowsSequence()
    {
        win.Owned = false;
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        state.Detach();
        Attach();
        Assert.Equal(1, mac.FormatRequests);
        state.UserSessionChanged();
        Assert.Single(mac.Boards);
        state.Reconcile();
        await Dispatch(TestContext.Current.CancellationToken); // The older Mac formats must not replace the Windows copy.
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(2, mac.Boards.Count);
    }

    [Fact]
    public async Task OnlyTheLatestMarkerSuppressesAMacCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        win.Owned = false;
        Attach();
        await Dispatch(ct);
        var oldMarker = Assert.Single(mac.Boards)[1];
        win.Sequence++;
        state.Reconcile();
        await Dispatch(ct);
        mac.Formats.Enqueue(Task.FromResult(Board(true, new PasteboardItem(PasteboardTypes.Utf8Text, []), oldMarker with { Data = [] })));
        state.MacChanged();
        await Dispatch(ct);
        Assert.Equal(ClipboardFlavor.Text, win.Published);
        Assert.Equal(Origin.Mac, state.Origin);
    }

    [Fact]
    public async Task TurningSyncOffStopsQueuedPublications()
    {
        var ct = TestContext.Current.CancellationToken;
        using var permit = new CancellationTokenSource();
        state.Attach(mac, true, ct, permit.Token);
        permit.Cancel();
        win.Sequence++;
        win.Owned = false;
        state.Reconcile();
        await Dispatch(ct);
        state.Settle(ct);
        Assert.Equal(0, win.Reads);
        Assert.Equal(ClipboardFlavor.None, win.Published);
        Assert.Empty(mac.Boards);
    }

    [Fact]
    public async Task SettleRendersMacFormatsBeforeDisabling()
    {
        var ct = TestContext.Current.CancellationToken;
        Attach();
        await Dispatch(ct);
        state.Settle(ct);
        Assert.Equal(ClipboardFlavor.Png | ClipboardFlavor.Dib, win.Rendered);
        Assert.Equal([true, false], mac.Monitoring);
    }

    [Fact(Timeout = 5000)]
    public async Task SuspendBudgetIncludesTimeQueuedBehindABusySta()
    {
        var ct = TestContext.Current.CancellationToken;
        Attach();
        await Dispatch(ct);
        var timer = NextDeadline(2);
        var suspended = state.SuspendAsync(ct);
        (await timer.WaitAsync(ct)).Cancel();
        await suspended.WaitAsync(ct);
        await Dispatch(ct);
        Assert.Equal(0, mac.DataRequests);
        Assert.Equal([true], mac.Monitoring);
    }

    [Fact(Timeout = 5000)]
    public async Task ReenablePushesCurrentCopyEvenIfSequenceHasNotChanged()
    {
        win.Owned = false;
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        state.Settle(TestContext.Current.CancellationToken);
        state.Enable(TestContext.Current.CancellationToken);
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.Equal(2, mac.Boards.Count);
        Assert.Equal([true, false, true], mac.Monitoring);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MonitoringFailureLeavesSyncDisabled(bool attach)
    {
        mac.RejectMonitor = true;
        if (attach) Assert.Throws<IOException>(() => Attach());
        else { Attach(false); Assert.Throws<IOException>(() => state.Enable(TestContext.Current.CancellationToken)); }
        Assert.False(state.Enabled);
        state.Reconcile();
        Assert.Empty(mac.Boards);
        mac.RejectMonitor = false;
        state.Enable(TestContext.Current.CancellationToken);
        Assert.True(state.Enabled);
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionChangeDuringPushWaitsForAnotherTrigger(bool triggerWhileBusy)
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.WriteGate = gate.Task;
        win.Owned = false;
        Attach();
        state.UserSessionChanged();
        if (triggerWhileBusy) state.Reconcile();
        gate.SetResult();
        await Dispatch(ct);
        if (!triggerWhileBusy)
        {
            Assert.Equal(1, win.Reads);
            state.Reconcile();
        }
        await Dispatch(ct);
        state.Reconcile();
        Assert.Equal(2, win.Reads);
        Assert.Equal(2, mac.Boards.Count);
        Assert.Equal(0, mac.FormatRequests);
    }

    [Fact(Timeout = 5000)]
    public async Task ExpiredSettleQueuesMonitorOffAfterThePush()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.WriteGate = gate.Task;
        win.Owned = false;
        Attach();
        state.Settle(new CancellationToken(true));
        Assert.Equal([true], mac.Monitoring);
        gate.SetResult();
        await Dispatch(ct);
        await Dispatch(ct);
        Assert.Single(mac.Boards);
        Assert.Equal([true, false], mac.Monitoring);
        Assert.False(state.Enabled);
    }

    [Fact(Timeout = 5000)]
    public async Task EnableWaitsForPendingStop()
    {
        var ct = TestContext.Current.CancellationToken;
        Attach();
        await Dispatch(TestContext.Current.CancellationToken);
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.PendingStop = stop.Task;
        state.Settle(new CancellationToken(true));
        var timer = NextDeadline();
        var enable = Task.Run(() => state.Enable(ct), ct);
        (await timer.WaitAsync(ct)).Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enable);
        stop.SetResult();
        state.Enable(ct);
        await Dispatch(TestContext.Current.CancellationToken);
        Assert.True(state.Enabled);
        Assert.Equal([true, false, true], mac.Monitoring);
    }
}
