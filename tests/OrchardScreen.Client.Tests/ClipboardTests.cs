using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class ClipboardTests
{
    // Live Mac reply to a fetch after the pasteboard held HTML and its plain text.
    private const string CapturedReply = "1F000000000000000000025A0000010E78DA7C50B94E0331101D8E0668002142A85CD07AA3341112211205520A4048D982D6DE7588255FB21D09FE1E8F63D862B3B8B2DE9B79C700C031009CB92D57B2A936512BD83D84CF1BAB2BE69C12950DF1DB09C497F5EB0B7265454B2D68E14EA2F88A932232EA964D70DC32DFFECEDD3E214C50893816A2C82C29ECB828AFA5128625F5242A4C90D6A07D51BF98F305B7AA9D4FF882386F396E5E97CD6D5CDF53A798341413954647438D70FCFFC0976FAB55F4D27CBE67B8DEA1FB4E70934F90BD1F9A0DF341C4C7A44FD1E01403FF85BDEBECA267AD8CA9205354B3A61FFD60287AFDFC51F79447DD19A6B3BED8E1F01DF2CCBE5AE3815AD35922AF808305052D1070E0D39F83F8010000FFFF";

    private static IReadOnlyList<PasteboardItem> Decode(byte[] message) =>
        Pasteboard.Decode(message[1..16], message[16..]);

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
    public void EmptyArchiveHasNoItems() => Assert.Empty(Pasteboard.Parse([]));

    [Fact]
    public void FetchIsEightBytes() => Assert.Equal("0B00000000000000", Convert.ToHexString(Messages.ClipboardFetch));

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

        var fetch = session.FetchClipboardAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Equal(4, (await fetch).Count);

        var random = new Random(1);
        byte[] text = new byte[200_000];
        random.NextBytes(text);
        PasteboardItem[] items = [new(PasteboardTypes.Utf8Text, text)];
        await session.SendClipboardAsync(items, ct);

        var input = stream.Sent.ToArray().AsMemory(21);
        var records = new List<byte[]>();
        while (!input.IsEmpty)
        {
            int len = Wire.U16(input.Span);
            records.Add(peer.Decrypt(input.Span.Slice(2, len)));
            input = input[(2 + len)..];
        }
        Assert.Equal(Messages.ClipboardFetch, records[4]);
        var sent = records.Skip(5).ToList();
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
        var fetch = session.FetchClipboardAsync(ct);
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fetch);
    }

    private static readonly byte[] Bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
        "0000000100000000000000000000044F");

    private static async Task<(RfbSession Session, DuplexStream Stream)> Start(Func<RecordLayer, byte[]> server, CancellationToken ct)
    {
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        var stream = new DuplexStream([.. Bootstrap, .. rekey, .. server(peer)]);
        var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        return (session, stream);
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
        var fetch = session.FetchClipboardAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Empty(await fetch);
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
        var abandoned = session.FetchClipboardAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        stream.Resume.SetResult();
        await key;
        var fetch = session.FetchClipboardAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Equal(4, (await fetch).Count);
    }

    [Fact(Timeout = 5000)]
    public async Task FetchAfterCloseFailsInsteadOfWaiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, stream) = await Start(_ => [], ct);
        using var _ = stream;
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.FetchClipboardAsync(ct));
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
