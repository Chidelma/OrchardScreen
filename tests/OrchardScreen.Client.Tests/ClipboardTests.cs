using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class ClipboardTests
{
    // Live Mac reply to a fetch after the pasteboard held HTML and its plain text.
    private const string CapturedReply = "1F000000000000000000025A0000010E78DA7C50B94E0331101D8E0668002142A85CD07AA3341112211205520A4048D982D6DE7588255FB21D09FE1E8F63D862B3B8B2DE9B79C700C031009CB92D57B2A936512BD83D84CF1BAB2BE69C12950DF1DB09C497F5EB0B7265454B2D68E14EA2F88A932232EA964D70DC32DFFECEDD3E214C50893816A2C82C29ECB828AFA5128625F5242A4C90D6A07D51BF98F305B7AA9D4FF882386F396E5E97CD6D5CDF53A798341413954647438D70FCFFC0976FAB55F4D27CBE67B8DEA1FB4E70934F90BD1F9A0DF341C4C7A44FD1E01403FF85BDEBECA267AD8CA9205354B3A61FFD60287AFDFC51F79447DD19A6B3BED8E1F01DF2CCBE5AE3815AD35922AF808305052D1070E0D39F83F8010000FFFF";

    private static IReadOnlyList<PasteboardItem> Decode(byte[] message) =>
        Pasteboard.Decode(message[1..16], message[16..]).Items.Single();

    [Fact]
    public void CapturedReplyDecodesEveryFlavorAndSkipsAliases()
    {
        var items = Decode(Convert.FromHexString(CapturedReply));
        Assert.Equal([PasteboardTypes.Html, PasteboardTypes.Utf8Text, "com.apple.traditional-mac-plain-text",
            PasteboardTypes.Utf16Text], items.Select(i => i.Type));
        Assert.Equal("<b>bold</b> probe", Encoding.UTF8.GetString(items[0].Data));
        Assert.Equal("bold probe", Encoding.UTF8.GetString(items[1].Data));
        Assert.Equal("bold probe", Encoding.BigEndianUnicode.GetString(items[3].Data));
    }

    [Fact]
    public void SentMessageHasHeaderSizesAndRoundTrips()
    {
        PasteboardItem[] items = [new(PasteboardTypes.Utf8Text, "中文 text"u8.ToArray()), new(PasteboardTypes.Png, [0x89, 0x50])];
        byte[] message = Pasteboard.Message(items);
        Assert.Equal("1F00000000000000", Convert.ToHexString(message, 0, 8));
        byte[] archive = Pasteboard.Build(items);
        Assert.Equal((uint)archive.Length, Wire.U32(message, 8));
        Assert.Equal((uint)(message.Length - 16), Wire.U32(message, 12));
        var decoded = Decode(message);
        Assert.Equal(items.Select(i => i.Type), decoded.Select(i => i.Type));
        Assert.Equal(items[0].Data, decoded[0].Data);
        Assert.Equal(items[1].Data, decoded[1].Data);
    }

    [Fact]
    public void Incompressible24MiBImageFitsAndOver32MiBThrows()
    {
        byte[] image = new byte[24 << 20];
        new Random(31).NextBytes(image);
        var packed = Pasteboard.Message([new PasteboardItem(PasteboardTypes.Png, image)]);
        Assert.True(image.AsSpan().SequenceEqual(Assert.Single(Decode(packed)).Data));
        byte[] tooLarge = new byte[(32 << 20) + 1];
        new Random(32).NextBytes(tooLarge);
        Assert.Throws<ArgumentException>(() => Pasteboard.Message([new PasteboardItem(PasteboardTypes.Png, tooLarge)]));
    }

    [Fact]
    public void EmptyArchiveHasNoItems() => Assert.Empty(Pasteboard.Parse([]));

    [Fact]
    public void FetchIsEightBytes() => Assert.Equal("0B00000000000000", Convert.ToHexString(Messages.ClipboardFetch(false, 0)));

    [Fact(Timeout = 5000)]
    public async Task FetchCompletesFromTheReaderAndLargeSendSpansRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        byte[] bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        byte[] reply = Convert.FromHexString(CapturedReply);
        // The reply arrives split across two records.
        using var stream = new DuplexStream([.. bootstrap, .. rekey, .. peer.Encrypt(reply[..100]), .. peer.Encrypt(reply[100..])]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);

        var fetch = session.RequestClipboardDataAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Equal(4, (await fetch).Items.Single().Count);

        var random = new Random(1);
        byte[] text = new byte[200_000];
        random.NextBytes(text);
        PasteboardItem[] items = [new(PasteboardTypes.Utf8Text, text)];
        await session.PublishClipboardAsync(items, false, ct);

        var input = stream.Sent.ToArray().AsMemory(87);
        var records = new List<byte[]>();
        while (!input.IsEmpty)
        {
            int len = Wire.U16(input.Span);
            records.Add(peer.Decrypt(input.Span.Slice(2, len)));
            input = input[(2 + len)..];
        }
        Assert.Equal(Messages.ClipboardFetch(false, 0), records[4]);
        Assert.Equal(Messages.AutoPasteboard(false), records[5]);
        var sent = records.Skip(6).ToList();
        Assert.True(sent.Count >= 4);
        Assert.All(sent, r => Assert.InRange(r.Length, 1, RecordLayer.MaxBody));
        Assert.Equal(text, Decode([.. sent.SelectMany(r => r)])[0].Data);
    }

    [Fact(Timeout = 5000)]
    public async Task PendingFetchFailsWhenTheSessionCloses()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        byte[] bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        using var stream = new DuplexStream([.. bootstrap, .. rekey]);
        var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        var fetch = session.RequestClipboardDataAsync(ct);
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fetch);
    }

    private static readonly byte[] Bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
        "0000000100000000000000000000044F");

    private static async Task<(RfbSession Session, DuplexStream Stream)> Start(Func<RecordLayer, byte[]> server, CancellationToken ct, TimeProvider? clock = null)
    {
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        var stream = new DuplexStream([.. Bootstrap, .. rekey, .. server(peer)]);
        var session = new RfbSession(new("localhost", "fixture")) { ClipboardClock = clock ?? TimeProvider.System };
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        return (session, stream);
    }

    [Fact(Timeout = 5000)]
    public async Task UserSessionChangeRaisesOnlyItsOwnEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(peer => peer.Encrypt(Convert.FromHexString("140000040001000B")), ct);
        await using var _ = session;
        using var __ = stream;
        int sessionChanges = 0, boardChanges = 0;
        session.UserSessionChanged += () => sessionChanges++;
        session.ClipboardChanged += () => boardChanges++;
        await session.ReadMessageAsync(ct);
        Assert.Equal(1, sessionChanges);
        Assert.Equal(0, boardChanges);
    }

    [Fact(Timeout = 5000)]
    public async Task OversizedReplyIsSkippedAndTheSessionKeepsReading()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] oversized = new byte[16 + 10];
        oversized[0] = 0x1f;
        Wire.Put32(oversized, 8, Pasteboard.MaxArchive + 1u);
        Wire.Put32(oversized, 12, 10);
        var (session, stream) = await Start(peer => [.. peer.Encrypt(oversized), .. peer.Encrypt([2])], ct);
        await using var _ = session;
        using var __ = stream;
        var fetch = session.RequestClipboardDataAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Empty((await fetch).Items);
        await session.ReadMessageAsync(ct); // Bell
        Assert.Equal(1, session.Counts["message 0x02"]);
    }

    [Fact(Timeout = 5000)]
    public async Task FetchCancelledBeforeSendingLeavesTheNextReplyToTheNextFetch()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(peer => peer.Encrypt(Convert.FromHexString(CapturedReply)), ct);
        await using var _ = session;
        using var __ = stream;
        stream.Pause = true;
        var key = session.SendKeyAsync(0xffe1, true, ct).AsTask();
        await stream.Entered.Task.WaitAsync(ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var abandoned = session.RequestClipboardDataAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        stream.Resume.SetResult();
        await key;
        var fetch = session.RequestClipboardDataAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Equal(4, (await fetch).Items.Single().Count);
    }

    [Fact(Timeout = 5000)]
    public async Task CancellationAfterTheWriteStartsPreservesTheRecordAndSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(peer => peer.Encrypt(Convert.FromHexString("1400000400010003")), ct);
        await using var _ = session;
        using var __ = stream;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await session.SetAutoPasteboardAsync(true, ct);
        ClipboardReply? answer = null;
        await session.DeclareClipboardAsync([new(PasteboardTypes.Png, [])], (token, _) =>
        { answer = token; return Task.CompletedTask; }, ct);
        await session.ReadMessageAsync(ct);
        Assert.NotNull(answer);
        stream.Pause = true;
        var send = answer([], cancel.Token);
        await stream.Entered.Task.WaitAsync(ct);
        cancel.Cancel();
        stream.Resume.SetResult();
        await send;
        await Assert.ThrowsAsync<InvalidOperationException>(() => answer([], ct));
        await session.SetAutoPasteboardAsync(false, ct);
        using var peer = new RecordLayer(new byte[16]);
        peer.Install(new byte[36]);
        var bytes = stream.Sent.ToArray().AsMemory(87);
        List<byte[]> records = [];
        while (!bytes.IsEmpty)
        {
            int length = Wire.U16(bytes.Span);
            records.Add(peer.Decrypt(bytes.Span.Slice(2, length)));
            bytes = bytes[(length + 2)..];
        }
        Assert.Equal("1F00000000000000000000040000000C789C63606060000000040001", Convert.ToHexString(records[^2]));
        Assert.Equal(Messages.AutoPasteboard(false), records[^1]);
    }

    [Theory(Timeout = 5000)]
    [InlineData(12, true)]
    [InlineData(12, false)]
    [InlineData(200_000, true)]
    [InlineData(200_000, false)]
    public async Task PublicationDisablesMonitoringForAllDataRecordsEvenIfCancelled(int size, bool resume)
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(_ => [], ct);
        await using var _ = session;
        using var __ = stream;
        byte[] text = new byte[size];
        new Random(31).NextBytes(text);
        var tag = new PasteboardItem("dev.orchardscreen.declaration.fixture", [1]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stream.Pause = true;
        var publish = session.PublishClipboardAsync([new(PasteboardTypes.Utf8Text, text), tag], resume, deadline.Token).AsTask();
        await stream.Entered.Task.WaitAsync(ct);
        deadline.Cancel();
        stream.Resume.SetResult();
        await publish;
        using var peer = new RecordLayer(new byte[16]);
        peer.Install(new byte[36]);
        var wire = stream.Sent.ToArray().AsMemory(87);
        List<byte[]> records = [];
        while (!wire.IsEmpty)
        {
            int length = Wire.U16(wire.Span);
            records.Add(peer.Decrypt(wire.Span.Slice(2, length)));
            wire = wire[(length + 2)..];
        }
        Assert.Equal(Messages.AutoPasteboard(false), records[4]);
        if (resume) Assert.Equal(Messages.AutoPasteboard(true), records[^1]);
        byte[] full = [.. records.Skip(5).SkipLast(resume ? 1 : 0).SelectMany(record => record)];
        Assert.Equal("1F00000000000000", Convert.ToHexString(full, 0, 8));
        var flavors = Decode(full);
        Assert.Collection(flavors,
            flavor => { Assert.Equal(PasteboardTypes.Utf8Text, flavor.Type); Assert.Equal(text, flavor.Data); },
            flavor => { Assert.Equal(tag.Type, flavor.Type); Assert.Equal(tag.Data, flavor.Data); });
    }

    [Fact(Timeout = 5000)]
    public async Task MonitoringOnlyAcceptsOneReplyPerDemandOfTheCurrentDeclaration()
    {
        var ct = TestContext.Current.CancellationToken;
        var cmd3 = Convert.FromHexString("1400000400010003");
        var (session, stream) = await Start(peer => [.. peer.Encrypt(cmd3), .. peer.Encrypt(cmd3), .. peer.Encrypt(cmd3)], ct);
        await using var _ = session;
        using var __ = stream;
        List<ClipboardReply> tokens = [];
        Task Capture(ClipboardReply token, CancellationToken _) { tokens.Add(token); return Task.CompletedTask; }
        await session.SetAutoPasteboardAsync(true, ct);
        await session.ReadMessageAsync(ct); // Another viewer's demand.
        Assert.Empty(tokens);
        await session.DeclareClipboardAsync([new(PasteboardTypes.Png, [])], Capture, ct);
        await session.ReadMessageAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Equal(2, tokens.Count);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokens[0]([], cancelled.Token));
        await tokens[0]([], ct);
        var sent = stream.Sent.Length;
        await Assert.ThrowsAsync<InvalidOperationException>(() => tokens[0]([], ct));
        Assert.Equal(sent, stream.Sent.Length);
        await session.PublishClipboardAsync([new(PasteboardTypes.Utf8Text, [1])], true, ct);
        sent = stream.Sent.Length;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokens[1]([], ct));
        Assert.Equal(sent, stream.Sent.Length);
    }

    [Fact(Timeout = 5000)]
    public async Task OnlyDemandRepliesPutClipboardDataOnTheWireWithMonitoringEnabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(peer => peer.Encrypt(Convert.FromHexString("1400000400010003")), ct);
        await using var _ = session;
        using var __ = stream;
        List<ClipboardReply> requests = [];
        Task Capture(ClipboardReply token, CancellationToken _) { requests.Add(token); return Task.CompletedTask; }
        await session.SetAutoPasteboardAsync(true, ct);
        await session.PublishClipboardAsync([new(PasteboardTypes.Utf8Text, [1])], true, ct);
        await session.DeclareClipboardAsync([new(PasteboardTypes.Png, [])], Capture, ct);
        await session.RevokeClipboardAsync(ct);
        await session.DeclareClipboardAsync([new(PasteboardTypes.Png, [])], Capture, ct);
        await session.ReadMessageAsync(ct);
        await Assert.Single(requests)([new(PasteboardTypes.Png, [7])], ct);
        await session.PublishClipboardAsync([new(PasteboardTypes.Png, [2])], false, ct);

        using var peer = new RecordLayer(new byte[16]);
        peer.Install(new byte[36]);
        var wire = stream.Sent.ToArray().AsMemory(87);
        bool monitoring = false;
        List<byte> direct = [], answers = [];
        while (!wire.IsEmpty)
        {
            int length = Wire.U16(wire.Span);
            var record = peer.Decrypt(wire.Span.Slice(2, length));
            wire = wire[(length + 2)..];
            if (record[0] == 0x15) monitoring = record[3] == 1;
            if (record[0] == 0x1f && record[2] == 0)
                (monitoring ? answers : direct).Add(Assert.Single(Assert.Single(Decode(record)).Data));
        }
        Assert.Equal(new byte[] { 7 }, answers);
        Assert.Equal(new byte[] { 1, 2 }, direct);
        Assert.False(monitoring);
    }

    // Deliver the timer callback independently of the monotonic timestamp, as on a real scheduler.
    private sealed class ReplyClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        public TimeSpan Due { get; private set; }
        public Action FireTimer { get; private set; } = null!;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            Due = due;
            FireTimer = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredDemandNeverStartsAWrite(bool empty)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ReplyClock();
        var (session, stream) = await Start(peer => peer.Encrypt(Convert.FromHexString("1400000400010003")), ct, clock);
        await using var _ = session;
        using var __ = stream;
        ClipboardReply? answer = null;
        await session.SetAutoPasteboardAsync(true, ct);
        await session.DeclareClipboardAsync([new(PasteboardTypes.Png, [])], (reply, expiry) =>
        { answer = reply; return Task.CompletedTask; }, ct);
        stream.Pause = true;
        var busy = session.SendKeyAsync(1, true, ct).AsTask();
        await stream.Entered.Task.WaitAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.NotNull(answer);
        var payload = empty ? Array.Empty<PasteboardItem>() : [new(PasteboardTypes.Png, [1])];
        var written = stream.Sent.Length;
        Task retry;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            var first = answer(payload, ct);
            Assert.Equal(TimeSpan.FromSeconds(25), clock.Due);
            clock.Advance(TimeSpan.FromSeconds(25) - TimeSpan.FromTicks(1));
            clock.FireTimer();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            // The timer woke the first wait one tick early. Start the fallback while
            // the key still owns the writer, then reach the exact deadline. Leave the
            // second timer undelivered so only the check inside the writer can reject it.
            retry = answer(payload, ct);
            Assert.False(retry.IsCompleted);
            Assert.Equal(written, stream.Sent.Length);
            clock.Advance(TimeSpan.FromTicks(1));
        }
        finally { stream.Resume.SetResult(); }
        await busy;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        written = stream.Sent.Length;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer([], ct));
        Assert.Equal(written, stream.Sent.Length);
    }

    [Fact(Timeout = 5000)]
    public async Task ExpiredFormatIsUnsolicitedWhileAbandonedZeroIdDataKeepsItsSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] Data(byte b) => Pasteboard.Message([new(PasteboardTypes.Png, [b])]);
        var (session, stream) = await Start(peer => [.. peer.Encrypt(Pasteboard.Message(new ClipboardMessage(1, 51, [[new("old", [])]]))),
            .. peer.Encrypt(Data(1)), .. peer.Encrypt(Data(2))], ct);
        await using var _ = session;
        using var __ = stream;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ClipboardHeader += (outgoing, h) => { if (outgoing && h.Span[0] == 11) sent.TrySetResult(); };
        using var cancel = new CancellationTokenSource();
        var format = session.RequestClipboardAsync(true, 51, cancel.Token);
        await sent.Task.WaitAsync(ct);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => format);
        ClipboardMessage? unsolicited = null;
        session.UnsolicitedClipboardReceived += board => unsolicited = board;
        await session.ReadMessageAsync(ct);
        Assert.Equal(51u, unsolicited?.RequestId);
        sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var abandon = new CancellationTokenSource();
        var first = session.RequestClipboardDataAsync(abandon.Token);
        await sent.Task.WaitAsync(ct);
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = session.RequestClipboardDataAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.False(second.IsCompleted);
        await session.ReadMessageAsync(ct);
        Assert.Equal(new byte[] { 2 }, (await second).Items[0][0].Data);
    }

    [Theory]
    [InlineData("empty", "nil latency=1001.0ms", false)]
    [InlineData("empty", "nil latency=1000.0ms", true)]
    [InlineData("silent", "nil latency=39999.9ms", false)]
    [InlineData("silent", "nil latency=40000.0ms", true)]
    public void ProbeRequiresTheControlTiming(string mode, string result, bool expected) =>
        Assert.Equal(expected, Cli.PromiseProbe.ControlLatencyMatches(mode, result));

    [Fact]
    public void ProbeRejectsWrongIdMarkerFormatsAndData()
    {
        var formats = new ClipboardMessage(1, 37, [[new("probe", []), new(PasteboardTypes.Utf8Text, [])]]);
        Cli.PromiseProbe.CheckBoard(formats, true, 37, "probe", "test", "probe");
        Assert.Throws<InvalidDataException>(() => Cli.PromiseProbe.CheckBoard(formats, true, 38));
        Assert.Throws<InvalidDataException>(() => Cli.PromiseProbe.CheckBoard(formats, true, 37, markerType: "other"));
        var bytes = formats with { Items = [[new("probe", [1]), new(PasteboardTypes.Utf8Text, "test"u8.ToArray())]] };
        Assert.Throws<InvalidDataException>(() => Cli.PromiseProbe.CheckBoard(bytes, true, 37));
        Assert.Throws<InvalidDataException>(() => Cli.PromiseProbe.CheckBoard(bytes with { Flags = 0 }, false, 37, "probe", "test"));
    }

    [Fact(Timeout = 5000)]
    public async Task FetchAfterCloseFailsInsteadOfWaiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(_ => [], ct);
        using var _ = stream;
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.RequestClipboardDataAsync(ct));
    }

    [Fact]
    public void EmptyDataReplyHasCanonicalArchive()
    {
        const string expected = "1F00000000000000000000040000000C789C63606060000000040001";
        Assert.Equal(expected, Convert.ToHexString(Pasteboard.Message(new ClipboardMessage(0, 0, []))));
    }

    [Fact]
    public void ArchivePreservesTwoItemsAndTheirFlavors()
    {
        byte[] archive = [.. Pasteboard.Build([new("one", [1]), new("two", [2])]), .. Pasteboard.Build([new("three", [3])])];
        var board = Pasteboard.Parse(archive);
        Assert.Equal(2, board.Count);
        Assert.Equal(["one", "two"], board[0].Select(f => f.Type));
        Assert.Equal(new byte[] { 3 }, Assert.Single(board[1]).Data);
    }

    [Fact(Timeout = 5000)]
    public async Task CleartextStatusPrecedesFirstRekeyWithViewerInfo()
    {
        byte[] viewerInfo = Convert.FromHexString("2100003E0001" + new string('0', 60) + "08" + new string('0', 58));
        Assert.Equal(viewerInfo, Messages.ViewerInfo());
        using var stream = new DuplexStream([.. Bootstrap[..24], 0x14, 0, 0, 4, 0, 1, 0, 4, .. Bootstrap[24..], .. new byte[36]]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        List<ushort> commands = [];
        session.MiscStatusReceived += commands.Add;
        await session.Initialize(new Transport(stream, null), new RecordLayer(new byte[16]), TestContext.Current.CancellationToken);
        Assert.Equal(new ushort[] { 4 }, commands);
        Assert.Equal(1, session.Counts["encoding 0x44f"]);
        byte[] prelude = [.. Messages.ClientInit, .. viewerInfo, .. Messages.Encryption1, .. Messages.Encryption2];
        Assert.Equal(prelude, stream.Sent.ToArray()[..prelude.Length]);
    }

    [Fact(Timeout = 5000)]
    public async Task RepliesMatchIdOrOldestWaiterOfSameKind()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] Reply(byte flags, uint id, string type) =>
            Pasteboard.Message(new ClipboardMessage(flags, id, [[new(type, [])]]));
        var (session, stream) = await Start(peer => [
            .. peer.Encrypt(Reply(0, 99, "unsolicited")),
            .. peer.Encrypt(Reply(0, 8, "by-id")),
            .. peer.Encrypt(Reply(0, 0, "oldest-data")),
            .. peer.Encrypt(Reply(0, 0, "next-data")),
            .. peer.Encrypt(Reply(0, 0, "no-data-waiter")),
            .. peer.Encrypt(Reply(1, 0, "promise"))], ct);
        await using var _ = session;
        using var __ = stream;
        List<ClipboardMessage> unsolicited = [];
        session.UnsolicitedClipboardReceived += unsolicited.Add;
        var promise = session.RequestClipboardAsync(true, 5, ct);
        var first = session.RequestClipboardAsync(false, 6, ct);
        var second = session.RequestClipboardAsync(false, 0, ct);
        var byId = session.RequestClipboardAsync(false, 8, ct);
        for (int i = 0; i < 6; i++) await session.ReadMessageAsync(ct);
        Assert.Equal(8u, (await byId).RequestId);
        Assert.Equal("by-id", (await byId).Items[0][0].Type);
        Assert.Equal("oldest-data", (await first).Items[0][0].Type);
        Assert.Equal("next-data", (await second).Items[0][0].Type);
        Assert.True((await promise).IsPromise);
        Assert.Equal(["unsolicited", "no-data-waiter"], unsolicited.Select(m => m.Items[0][0].Type));
    }

    private sealed class DuplexStream(byte[] inbound) : MemoryStream(inbound)
    {
        internal readonly MemoryStream Sent = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Pause;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            if (Pause)
            {
                Entered.TrySetResult();
                await Resume.Task.WaitAsync(ct);
                Pause = false;
            }
            lock (Sent) Sent.Write(bytes.Span);
        }
    }
}
