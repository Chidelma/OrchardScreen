using System.Threading.Channels;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Viewer.Tests;

public class ClipboardStateTests
{
    private static ClipboardMessage Board(bool formats, params PasteboardItem[] items) => new((byte)(formats ? 1 : 0), 0, [items]);

    private sealed class Mac : IMacClipboard
    {
        public readonly List<bool> Monitoring = [];
        public readonly List<IReadOnlyList<PasteboardItem>> Offers = [];
        public readonly List<IReadOnlyList<PasteboardItem>> Replies = [];
        public readonly Queue<Task<ClipboardMessage>> Formats = new();
        public Task<ClipboardMessage> Data = Task.FromResult(Board(false, new PasteboardItem(PasteboardTypes.Png, [1])));
        public readonly TaskCompletionSource DataFetchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FormatRequests, DataRequests, Revokes;
        public bool RejectData, RejectMonitor;
        public Func<Task>? BeforeMarkedWrite;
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
        public ClipboardDemand? Demand;
        public Action? BeforeDeclare;
        public Task Request() => Demand?.Invoke(Fulfil, CancellationToken.None) ?? Task.CompletedTask;
        public Task Declare(IReadOnlyList<PasteboardItem> formats, ClipboardDemand demand, CancellationToken ct)
        {
            BeforeDeclare?.Invoke();
            Offers.Add(formats);
            Demand = demand;
            return Task.CompletedTask;
        }
        public int Publications;
        public Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct)
        {
            Publications++;
            if (!resumeMonitoring) Monitoring.Add(false);
            return Fulfil(flavors, ct);
        }
        public async Task Fulfil(IReadOnlyList<PasteboardItem> flavors, CancellationToken ct)
        {
            if (flavors.Count == 2 && BeforeMarkedWrite != null) await BeforeMarkedWrite().ConfigureAwait(false);
            if (RejectData && flavors.Count != 0) throw new ArgumentException("Compressed size");
            Replies.Add(flavors);
        }
        public Task Revoke(CancellationToken ct) { Revokes++; return Task.CompletedTask; }
    }

    private sealed class Windows : IWindowsClipboard
    {
        public uint Sequence { get; set; } = 1;
        public bool Owned { get; set; }
        public string? Type;
        public string Text = "hello";
        internal static readonly byte[] Image = [0x89, 0x50];
        public bool Busy, Concealed;
        public int Reads, Clears;
        public ClipboardFlavor Published, Rendered;
        public string? Inspect() => Type;
        public Task<WindowsSnapshot?> ReadAsync(uint expectedSequence)
        {
            Assert.Equal(Sequence, expectedSequence);
            Reads++;
            return Task.FromResult<WindowsSnapshot?>(Busy ? null : Type == PasteboardTypes.Png
                ? new(Sequence, null, Image) : new(Sequence, Text, null));
        }
        public bool Publish(ClipboardFlavor formats, bool concealed, uint expected)
        {
            Assert.Equal(Sequence, expected);
            (Owned, Published, Concealed) = (true, formats, concealed);
            Sequence++;
            return true;
        }
        public bool Render(ClipboardFlavor format, WindowsContent content)
        {
            Assert.NotNull(content.Bitmap);
            Rendered |= format;
            return true;
        }
        public bool RenderAll(ClipboardFlavor formats, WindowsContent content) => Render(formats, content);
        public void ClearOwned() { if (Owned) { Clears++; Published = 0; } }
    }

    private readonly Mac mac = new();
    private readonly Windows win = new();
    private readonly ClipboardState state;
    private readonly Channel<Action> posted = Channel.CreateUnbounded<Action>();
    private Action<CancellationTokenSource, TimeSpan>? nextDeadline;
    public ClipboardStateTests() => state = new(win, image => Task.FromResult<ClipboardBitmap?>(new(image.Data, [2])),
        action => posted.Writer.TryWrite(action), (source, due) => Interlocked.Exchange(ref nextDeadline, null)?.Invoke(source, due));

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
    private async Task Dispatch() => (await posted.Reader.ReadAsync(TestContext.Current.CancellationToken))();

    [Fact]
    public void UnreadableTextLeavesPreviousDeclarationAndRetriesTheSameSequence()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        win.Sequence++;
        win.Type = PasteboardTypes.Utf8Text;
        win.Busy = true;
        state.WindowsChanged();
        Assert.Equal(0, mac.Revokes);
        Assert.Equal(Origin.Windows, state.Origin);
        win.Busy = false;
        state.WindowsChanged();
        Assert.Equal(1, mac.Publications);
    }

    [Fact(Timeout = 5000)]
    public async Task LateDataServesTheNextRenderWithOneFetch()
    {
        Attach();
        await Dispatch();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MonitoringWriteFailureLeavesSyncDisabledAndCanEnableLater(bool attach)
    {
        var ct = TestContext.Current.CancellationToken;
        mac.RejectMonitor = true;
        if (attach) Assert.Throws<IOException>(() => Attach());
        else { Attach(false); Assert.Throws<IOException>(() => state.Enable(ct)); }
        Assert.False(state.Enabled);
        win.Type = PasteboardTypes.Png;
        Assert.False(state.WindowsChanged());
        Assert.Empty(mac.Offers);
        mac.RejectMonitor = false;
        state.Enable(ct);
        Assert.True(state.Enabled);
    }

    [Fact(Timeout = 5000)]
    public async Task EnableWaitsForPendingStopAndPreservesOldDemandUntilItCommits()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.PendingStop = stop.Task;
        state.Settle(new CancellationToken(true));
        var ct = TestContext.Current.CancellationToken;
        var timer = NextDeadline();
        var enable = Task.Run(() => state.Enable(ct), ct);
        (await timer.WaitAsync(ct)).Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enable);
        Assert.Equal([true, false], mac.Monitoring);
        Assert.True(state.Enabled); // Last confirmed wire state, with publications still disabled.
        var demand = mac.Request();
        await Dispatch();
        await demand;
        Assert.Equal(Windows.Image, Assert.Single(Assert.Single(mac.Replies)).Data);
        stop.SetResult();
        state.Enable(TestContext.Current.CancellationToken);
        await Dispatch(); // The old stop completion must not disable the new monitoring cycle.
        Assert.True(state.Enabled);
        Assert.Equal(Origin.None, state.Origin);
        Assert.Equal([true, false, true], mac.Monitoring);
    }

    [Fact]
    public async Task SyncOffStopsQueuedWindowsAndMacPublicationsBeforeSettle()
    {
        using var permit = new CancellationTokenSource();
        state.Attach(mac, true, TestContext.Current.CancellationToken, permit.Token);
        permit.Cancel();
        win.Sequence++;
        win.Type = PasteboardTypes.Utf8Text;
        Assert.False(state.WindowsChanged());
        await Dispatch(); // Mac formats were requested before off, but are only now dispatched.
        Assert.False(win.Owned);
        state.Settle(TestContext.Current.CancellationToken);
        win.Sequence++;
        Assert.False(state.WindowsChanged());
        Assert.Empty(mac.Replies);
        Assert.Empty(mac.Offers);
    }

    [Fact]
    public async Task FailedReplacementLeavesItsPredecessorsDemandAnswerable()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        win.Sequence++;
        Task? demand = null;
        mac.BeforeDeclare = () => { demand = mac.Request(); throw new OperationCanceledException(); };
        Assert.Throws<OperationCanceledException>(() => state.WindowsChanged());
        await Dispatch();
        await demand!;
        Assert.Empty(Assert.Single(mac.Replies));
        Assert.Single(mac.Offers);
        Assert.Equal(Origin.Windows, state.Origin);
    }

    [Fact]
    public void ScreenshotBeforeConnectionIsDeclaredWithoutReading()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        Assert.Equal([true], mac.Monitoring);
        Assert.Contains(Assert.Single(mac.Offers), f => f.Type == PasteboardTypes.Png);
        Assert.Equal(0, win.Reads);
        Assert.Equal(0, mac.FormatRequests);
        win.Sequence++;
        win.Type = null;
        state.WindowsChanged();
        Assert.Equal(1, mac.Revokes);
        Assert.Equal(Origin.None, state.Origin);
    }

    [Fact]
    public async Task NewTextIsSentWithItsMarkerAndNoDemandCanOverwriteIt()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        var oldImageRequest = mac.Request();
        win.Type = PasteboardTypes.Utf8Text;
        win.Text = "new\r\ntext";
        win.Sequence++;
        state.WindowsChanged();
        await Dispatch();
        await oldImageRequest;
        var sent = Assert.Single(mac.Replies);
        Assert.Equal("new\ntext"u8.ToArray(), Assert.Single(sent, f => f.Type == PasteboardTypes.Utf8Text).Data);
        Marker(sent, data: true);
        Assert.Equal(1, mac.Publications);
        await mac.Request();
        Assert.Single(mac.Replies);
        Assert.Single(mac.Offers);
        Assert.Equal(1, win.Reads);
    }

    [Fact]
    public async Task EagerTextEchoPreservesWindowsRichClipboard()
    {
        win.Type = PasteboardTypes.Utf8Text;
        Attach();
        var marker = Marker(Assert.Single(mac.Replies), data: true);
        uint before = win.Sequence;
        mac.Formats.Enqueue(Task.FromResult(Board(true, new PasteboardItem(PasteboardTypes.Utf8Text, []), marker with { Data = [] })));
        state.MacChanged();
        await Dispatch();
        Assert.False(win.Owned);
        Assert.Equal(before, win.Sequence);
        Assert.Equal(Origin.Windows, state.Origin);
        Assert.Empty(mac.Offers);
        await mac.Request();
        Assert.Single(mac.Replies);
    }

    [Fact]
    public void OversizedTextReportsTheLimitAndReleasesPreviousImage()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        string? notice = null;
        state.Notice += n => notice = n;
        win.Type = PasteboardTypes.Utf8Text;
        win.Text = new string('a', ClipboardFormats.TextLimit + 1);
        win.Sequence++;
        state.WindowsChanged();
        Assert.Contains("limit 4 MB", notice);
        Assert.Empty(mac.Replies);
        Assert.Single(mac.Offers);
        Assert.Equal(1, mac.Revokes);
    }

    [Fact]
    public async Task AttachPublishesDelayedFormatsAndIgnoresItsOwnUpdates()
    {
        Attach();
        await Dispatch();
        Assert.Equal(ClipboardFlavor.Png | ClipboardFlavor.Dib, win.Published);
        Assert.True(win.Concealed);
        state.WindowsChanged();
        Assert.Empty(mac.Offers);
        Assert.Equal(0, mac.DataRequests);
        mac.Formats.Enqueue(Task.FromResult(Board(true, new PasteboardItem("unsupported", []))));
        state.MacChanged();
        await Dispatch();
        Assert.Equal(1, win.Clears);
    }

    [Fact]
    public void EnableIgnoresExistingCopyEvenIfAnUpdateIsQueued()
    {
        win.Type = PasteboardTypes.Utf8Text;
        Attach(false);
        win.Sequence++;
        state.Enable(TestContext.Current.CancellationToken);
        state.WindowsChanged();
        Assert.Empty(mac.Offers);
        Assert.Equal(0, mac.FormatRequests);
        Assert.Equal([true], mac.Monitoring);
        win.Sequence++;
        state.WindowsChanged();
        Assert.Single(mac.Replies);
    }

    [Fact]
    public async Task ChangesDuringAnOutstandingRequestGetOneFollowup()
    {
        Attach();
        state.MacChanged();
        state.MacChanged();
        Assert.Equal(1, mac.FormatRequests);
        await Dispatch();
        Assert.False(win.Owned);
        await Dispatch();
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
        win.Type = PasteboardTypes.Utf8Text;
        if (notified) state.WindowsChanged();
        await Dispatch();
        Assert.False(win.Owned);
    }

    private static PasteboardItem Marker(IReadOnlyList<PasteboardItem> offer, bool data = false)
    {
        var marker = Assert.Single(offer, f => f.Type.StartsWith("dev.orchardscreen.declaration.", StringComparison.Ordinal));
        Assert.Equal(data ? new byte[] { 1 } : [], marker.Data);
        return marker;
    }

    [Fact]
    public async Task EchoPreservesWindowsCopyAndFulfilsRequestsBeforeAndAfterFormatReply()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        uint sequence = win.Sequence;
        var formats = new TaskCompletionSource<ClipboardMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.Formats.Enqueue(formats.Task);
        state.MacChanged();
        Assert.Equal(Origin.Windows, state.Origin);
        await RequestImage();

        // The Mac can add flavors and change their order. Find the marker across the whole archive.
        formats.SetResult(new(1, 12, [[new(PasteboardTypes.Utf8Text, [])], [Marker(Assert.Single(mac.Offers))]]));
        await Dispatch();
        Assert.Equal(Origin.Windows, state.Origin);
        Assert.False(win.Owned);
        Assert.Equal(sequence, win.Sequence);
        Assert.Equal(0, win.Clears);
        Assert.Equal(0, mac.DataRequests);
        await RequestImage();

        async Task RequestImage()
        {
            var reply = mac.Request();
            Assert.False(reply.IsCompleted);
            await Dispatch();
            await reply;
            var flavor = Assert.Single(mac.Replies[^1]);
            Assert.Equal(PasteboardTypes.Png, flavor.Type);
            Assert.Equal(Windows.Image, flavor.Data);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealMacCopyAfterDeclarationPublishesEvenWithAnOlderMarker(bool includeOlderMarker)
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        var old = Marker(Assert.Single(mac.Offers));
        win.Sequence++;
        state.WindowsChanged();
        Assert.NotEqual(old.Type, Marker(mac.Offers[^1]).Type);

        PasteboardItem text = new(PasteboardTypes.Utf8Text, []);
        mac.Formats.Enqueue(includeOlderMarker ? Task.FromResult(Board(true, text, old)) : Task.FromResult(Board(true, text)));
        state.MacChanged();
        await Dispatch();
        Assert.True(win.Owned);
        Assert.Equal(ClipboardFlavor.Text, win.Published);
        Assert.Equal(Origin.Mac, state.Origin);
        await mac.Request();
        Assert.Empty(mac.Replies);
    }

    [Fact]
    public async Task LateEchoOfOldDeclarationCannotRetireNewerWindowsCopy()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        mac.Formats.Enqueue(Task.FromResult(Board(true, mac.Offers[0].ToArray())));
        state.MacChanged();
        win.Sequence++;
        state.WindowsChanged();
        await Dispatch();
        Assert.Equal(Origin.Windows, state.Origin);
        Assert.False(win.Owned);
        Assert.Equal(2, mac.Offers.Count);
    }

    [Fact]
    public async Task PngAndDibRenderFromOneFetch()
    {
        Attach();
        await Dispatch();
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
        await Dispatch();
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
    public async Task RequestsGetDataOrEmptyOnlyWhenWeOwnTheDeclaration()
    {
        Attach(false);
        await mac.Request();
        state.Enable(TestContext.Current.CancellationToken);
        await mac.Request();
        Assert.Empty(mac.Replies);
        win.Type = PasteboardTypes.Png;
        win.Sequence++;
        state.WindowsChanged();
        await Request();
        Assert.Equal(Windows.Image, Assert.Single(mac.Replies[0]).Data);
        Assert.Equal(0, mac.Publications);
        mac.RejectData = true;
        await Request();
        Assert.Empty(mac.Replies[1]);
        win.Busy = true;
        await Request();
        Assert.Empty(mac.Replies[2]);

        async Task Request()
        {
            var response = mac.Request();
            await Dispatch();
            await response;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettlesTheOwedSideBeforeStoppingMonitoring(bool fromWindows)
    {
        if (fromWindows) win.Type = PasteboardTypes.Png;
        Attach();
        if (!fromWindows) await Dispatch();
        state.Settle(TestContext.Current.CancellationToken);
        Assert.Equal([true, false], mac.Monitoring);
        if (fromWindows) { Assert.Single(mac.Replies); Assert.Equal(1, mac.Publications); }
        else Assert.Equal(win.Published, win.Rendered);
        Assert.Equal(Origin.None, state.Origin);
    }

    [Fact]
    public async Task SuspendSendsTheImageRetiresQueuedDemandsAndKeepsSyncEnabled()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        var declarationMarker = Marker(Assert.Single(mac.Offers));
        var settled = state.SuspendAsync(TestContext.Current.CancellationToken);
        var queuedDemand = mac.Request();
        await Dispatch();
        await settled;
        await Dispatch();
        await queuedDemand;
        await mac.Request();
        var full = Assert.Single(mac.Replies);
        Assert.Equal(Windows.Image, Assert.Single(full, f => f.Type == PasteboardTypes.Png).Data);
        var settledMarker = Marker(full, data: true);
        Assert.Equal(1, mac.Publications);
        Assert.NotEqual(declarationMarker.Type, settledMarker.Type);
        Assert.Equal([true], mac.Monitoring);

        mac.Formats.Enqueue(Task.FromResult(Board(true, settledMarker with { Data = [] })));
        state.MacChanged();
        await Dispatch();
        Assert.False(win.Owned);
        win.Sequence++;
        state.WindowsChanged();
        Assert.Equal(2, mac.Offers.Count);
    }

    [Fact]
    public async Task SuspendRendersEveryMacFormatAndContinuesToObserveMacChanges()
    {
        Attach();
        await Dispatch();
        state.Render(ClipboardFlavor.Png);
        var settle = state.SuspendAsync(TestContext.Current.CancellationToken);
        await Dispatch();
        await settle;
        Assert.Equal(win.Published, win.Rendered);
        Assert.Equal(1, mac.DataRequests);
        Assert.Equal([true], mac.Monitoring);
        state.MacChanged();
        await Dispatch();
        Assert.Equal(2, mac.FormatRequests);
    }

    [Fact(Timeout = 5000)]
    public async Task DemandDeadlineCannotQueueAnEmptyReplyBehindTheSuspendWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        win.Type = PasteboardTypes.Png;
        Attach();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mac.BeforeMarkedWrite = () => { entered.SetResult(); return finish.Task; };
        var suspend = state.SuspendAsync(ct);
        var sta = Task.Run(Dispatch, ct);
        await entered.Task.WaitAsync(ct);
        // Expire the read before it can run on the STA. Request returns once its
        // empty fallback is waiting for the writer held by suspend.
        nextDeadline = (source, due) => { Assert.Equal(TimeSpan.FromSeconds(5), due); source.Cancel(); };
        Task demand;
        try
        {
            demand = mac.Request();
            Assert.False(demand.IsCompleted);
            Assert.Empty(mac.Replies);
        }
        finally { finish.SetResult(); }
        await sta;
        await suspend;
        await Dispatch();
        await demand;
        Assert.Equal(Windows.Image, Assert.Single(Assert.Single(mac.Replies), f => f.Type == PasteboardTypes.Png).Data);
    }

    [Fact(Timeout = 5000)]
    public async Task TimedOutSuspendLeavesMacFormatsAvailableForALaterPaste()
    {
        Attach();
        await Dispatch();
        var data = mac.Data;
        var pending = new TaskCompletionSource<ClipboardMessage>();
        mac.Data = pending.Task;
        using var deadline = new CancellationTokenSource();
        var suspend = state.SuspendAsync(deadline.Token);
        var ct = TestContext.Current.CancellationToken;
        var rendering = Task.Run(Dispatch, ct);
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
    public async Task SuspendBudgetIncludesTimeQueuedBehindABusySta()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        var ct = TestContext.Current.CancellationToken;
        var timer = NextDeadline(2);
        var suspended = state.SuspendAsync(ct);
        Assert.False(suspended.IsCompleted);
        (await timer.WaitAsync(ct)).Cancel();
        await suspended.WaitAsync(ct);
        await Dispatch();
        Assert.Empty(mac.Replies);
        Assert.Equal(0, win.Reads);
        Assert.Equal([true], mac.Monitoring);
        var demand = mac.Request();
        await Dispatch();
        await demand;
        Assert.Single(mac.Replies);
    }

    [Fact(Timeout = 5000)]
    public async Task SettlementSharesOneDeadlineWithRenderAndDisable()
    {
        Attach();
        await Dispatch();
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
    public async Task ClosingWithAQueuedDemandPreservesTheSettledData()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        var queued = mac.Request();
        state.Settle(TestContext.Current.CancellationToken);
        await Dispatch();
        await queued;
        Assert.Equal(Windows.Image, Assert.Single(Assert.Single(mac.Replies), f => f.Type == PasteboardTypes.Png).Data);
        Assert.Equal([true, false], mac.Monitoring);
    }

    [Fact(Timeout = 5000)]
    public async Task BusyClipboardThreadStillAnswersEachOwedRequest()
    {
        win.Type = PasteboardTypes.Png;
        Attach();
        // Leave both posted reads in the queue until their deadlines pass.
        var ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 2; i++)
        {
            var timer = NextDeadline();
            var request = mac.Request();
            (await timer.WaitAsync(ct)).Cancel();
            await request.WaitAsync(ct);
        }
        Assert.Equal(2, mac.Replies.Count);
        Assert.All(mac.Replies, Assert.Empty);
        await Dispatch();
        await Dispatch();
        Assert.Equal(0, win.Reads);
    }

    [Fact]
    public async Task NewlyConcealedDataCannotRenderIntoAPublicDeclaration()
    {
        mac.Formats.Enqueue(Task.FromResult(Board(true, new PasteboardItem(PasteboardTypes.Png, []))));
        mac.Data = Task.FromResult(Board(false, new PasteboardItem(PasteboardTypes.Png, [1]), new(PasteboardTypes.Concealed, [])));
        Attach();
        await Dispatch();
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
        await Dispatch();
        state.Render(ClipboardFlavor.Dib);
        state.Detach();
        Assert.Equal(win.Published, win.Rendered);
        Assert.Equal(1, mac.DataRequests);
        Assert.Equal(0, win.Clears);
    }
}
