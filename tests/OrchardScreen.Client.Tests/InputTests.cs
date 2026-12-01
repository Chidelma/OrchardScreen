using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class InputTests
{
    [Fact]
    public void KeyEventsPreserveAllKeysymBitsAndUseZeroPadding()
    {
        Assert.Equal("040100000000FFE1", Convert.ToHexString(Messages.KeyEvent(0xffe1, true)));
        Assert.Equal("040000001008FD03", Convert.ToHexString(Messages.KeyEvent(0x1008fd03, false)));
    }

    [Theory]
    [InlineData(PointerButtons.None, "00")]
    [InlineData(PointerButtons.Left, "01")]
    [InlineData(PointerButtons.Right, "02")]
    [InlineData(PointerButtons.Middle, "04")]
    [InlineData(PointerButtons.ScrollUp, "08")]
    [InlineData(PointerButtons.ScrollDown, "10")]
    [InlineData(PointerButtons.ScrollLeft, "20")]
    [InlineData(PointerButtons.ScrollRight, "40")]
    [InlineData(PointerButtons.Middle | PointerButtons.Left | PointerButtons.ScrollDown, "15")]
    public void PointerEventsCarryButtonStateAndBigEndianPixelCoordinates(PointerButtons buttons, string mask)
    {
        Assert.Equal($"05{mask}1234FEDC", Convert.ToHexString(Messages.PointerEvent(0x1234, 0xfedc, buttons)));
    }

    // Duplex replay stream. Hold one socket write open, independently of OS buffer sizes.
    private sealed class PausedWriteStream(byte[] inbound) : MemoryStream(inbound)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Pause;
        internal readonly MemoryStream Sent = new();
        internal int Writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Writes);
            if (Pause)
            {
                Entered.TrySetResult();
                await Resume.Task.WaitAsync(ct);
            }
            lock (Sent) Sent.Write(bytes.Span);
        }

        internal List<string> DecryptSent(RecordLayer peer)
        {
            var input = Sent.ToArray().AsMemory(21); // Skip the cleartext prelude.
            var messages = new List<string>();
            while (!input.IsEmpty)
            {
                int length = Wire.U16(input.Span);
                messages.Add(Convert.ToHexString(peer.Decrypt(input.Span.Slice(2, length))));
                input = input[(2 + length)..];
            }
            return messages;
        }
    }

    [Theory(Timeout = 5000)]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollDown, false, 10, 20, 256, 256, "10@10,20 10@10,20 01@10,20")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollDown, true, 10, 20, 256, 256, "10@10,20 10@10,20 01@10,20 01@11,20 01@10,20")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollUp, true, 255, 0, 256, 256, "08@255,0 08@255,0 01@255,0 01@254,0 01@255,0")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollRight, true, 0, 1, 1, 2, "40@0,1 40@0,1 01@0,1 01@0,0 01@0,1")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollDown, true, 0, 0, 1, 1, "10@0,0 10@0,0 01@0,0")]
    [InlineData(PointerButtons.ScrollDown, false, 10, 20, 256, 256, "10@10,20 00@10,20 10@10,20 00@10,20")]
    [InlineData(PointerButtons.Right | PointerButtons.ScrollDown, true, 10, 20, 256, 256, "12@10,20 02@10,20 12@10,20 02@10,20")]
    public async Task WheelBatchEndsAtTheRealPointerBeforeItsRelease(PointerButtons buttons, bool refresh,
        int x, int y, int width, int height, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        byte[] bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        using var stream = new PausedWriteStream([.. bootstrap, .. rekey]);
        await using var session = new RfbSession(new("localhost", "fixture", LogicalWidth: width, LogicalHeight: height));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendScrollAsync(0, 0, PointerButtons.ScrollUp, 0, ct); });

        int writes = stream.Writes;
        await session.SendScrollAsync(x, y, buttons, 2, refresh, ct);
        Assert.Equal(writes + 1, stream.Writes);

        await session.SendPointerAsync(x, y, PointerButtons.None, ct);
        var pointers = stream.DecryptSent(peer).Where(m => m.StartsWith("05", StringComparison.Ordinal))
            .Select(m => $"{m[2..4]}@{Convert.ToInt32(m[4..8], 16)},{Convert.ToInt32(m[8..12], 16)}");
        Assert.Equal($"{expected} 00@{x},{y}", string.Join(" ", pointers));
    }

    [Theory(Timeout = 5000)]
    [InlineData(1532, 904, 1387, 531, 1387, 531, 1388)]
    [InlineData(3064, 1808, 1387, 531, 2774, 1062, 2776)]
    [InlineData(3064, 1808, 1531, 903, 3062, 1806, 3060)]
    [InlineData(766, 452, 0, 0, 0, 0, 1)]
    [InlineData(766, 452, 1531, 903, 765, 451, 764)]
    public async Task PointerAndWheelScaleLogicalPointsIntoTheCurrentWireCanvas(int backingWidth, int backingHeight,
        int x, int y, int wireX, int wireY, int adjacentWireX)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        // ServerInit still describes the pre-existing 1080p framebuffer. Until the first
        // layout, the requested display has 1920×1080 points and a 4K backing canvas.
        byte[] bootstrap = Convert.FromHexString("078004382018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        byte[] update = Convert.FromHexString("00000001000000000000000000000451000A000505FC0388" +
            $"{backingWidth:X4}{backingHeight:X4}");
        using var stream = new PausedWriteStream([.. bootstrap, .. rekey, .. peer.Encrypt(update)]);
        await using var session = new RfbSession(new("localhost", "fixture", LogicalWidth: 1920, LogicalHeight: 1080,
            RenderWidth: 3840, RenderHeight: 2160));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);

        Assert.Equal((1920, 1080), session.InputSize);
        (int Width, int Height)? sizeAtLayout = null;
        session.LayoutChanged += _ => sizeAtLayout = session.InputSize;
        await session.SendPointerAsync(1919, 1079, PointerButtons.Left, ct);
        await session.SendScrollAsync(1919, 1079, PointerButtons.ScrollDown, 1, ct);

        await session.ReadMessageAsync(ct);
        Assert.Equal((1532, 904), sizeAtLayout);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendPointerAsync(1532, 0, PointerButtons.None, ct); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendScrollAsync(0, 904, PointerButtons.ScrollDown, 1, ct); });
        await session.SendPointerAsync(x, y, PointerButtons.None, ct);
        await session.SendScrollAsync(x, y, PointerButtons.Left | PointerButtons.ScrollDown, 1, true, ct);
        string position = $"{wireX:X4}{wireY:X4}";
        Assert.Equal(["05010EFE086E", "05100EFE086E", "05000EFE086E", "0500" + position, "0510" + position,
            "0501" + position, $"0501{adjacentWireX:X4}{wireY:X4}", "0501" + position],
            stream.DecryptSent(peer).Where(m => m.StartsWith("05", StringComparison.Ordinal)));
    }

    [Fact(Timeout = 5000)]
    public async Task ConcurrentInputAndLayoutRearmProduceContiguousAuthenticatedRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        byte[] bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        // Compact 256 x 256 layout (version 5) and DeviceInfo in one update.
        byte[] update = Convert.FromHexString("00000002000000000100010000000451000A00050100010001000100" +
            "0000000000000000000004560000");
        using var stream = new PausedWriteStream([.. bootstrap, .. rekey, .. peer.Encrypt(update)]);
        var io = new Transport(stream, null);
        await using var session = new RfbSession(new("localhost", "fixture", LogicalWidth: 256, LogicalHeight: 256));
        await session.Initialize(io, new RecordLayer(wrap), ct);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendPointerAsync(-1, 0, PointerButtons.None, ct); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendPointerAsync(0, 256, PointerButtons.None, ct); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendPointerAsync(0, 0, (PointerButtons)128, ct); });

        // The first input occupies the writer while the reader and other input producers queue.
        stream.Pause = true;
        var first = session.SendKeyAsync(0xffe1, true, ct).AsTask();
        await stream.Entered.Task.WaitAsync(ct);
        var reader = session.ReadMessageAsync(ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var skipped = session.SendKeyAsync(0, false, cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => skipped);

        const int producers = 48;
        using var queued = new CountdownEvent(producers);
        var workers = Enumerable.Range(0, producers).Select(i => Task.Run(async () =>
        {
            var send = i % 2 == 0 ? session.SendKeyAsync((uint)i, false, ct) :
                session.SendPointerAsync(i, i + 1, PointerButtons.None, ct);
            queued.Signal();
            await send;
        }, ct)).ToArray();
        await Task.Run(() => queued.Wait(ct), ct);
        stream.Resume.SetResult();
        await Task.WhenAll(workers.Append(first).Append(reader));

        // Validate the peer's SHA-1 sequence and CBC chain from sequence zero, including startup.
        var messages = stream.DecryptSent(peer);
        messages.RemoveRange(0, 4);
        Assert.Equal("040100000000FFE1", messages[0]);
        int layout = messages.IndexOf("09000001FFFFFFFF0000000001000100");
        Assert.InRange(layout, 1, messages.Count - 2);
        const string fullRequest = "03000000000001000100";
        Assert.Equal(fullRequest, messages[layout + 1]);
        Assert.Single(messages, m => m == fullRequest);
        foreach (int i in Enumerable.Range(0, producers))
        {
            string expected = i % 2 == 0 ? $"04000000{i:X8}" : $"0500{i:X4}{i + 1:X4}";
            Assert.Contains(expected, messages);
        }
        Assert.Equal(1 + producers + 2, messages.Count);
    }

    [Fact(Timeout = 5000)]
    public async Task RekeyWaitsForTheOldWriteAndKeepsTheSequenceAcrossKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stream = new PausedWriteStream([]) { Pause = true };
        using var io = new Transport(stream, null) { Records = new RecordLayer(new byte[16]) };
        using var peer = new RecordLayer(new byte[16]);
        byte[] initial = new byte[36], next = Enumerable.Repeat((byte)1, 36).ToArray();
        peer.Install(initial);
        await io.InstallRekey(initial, ct);
        var write = io.Send("old", [1], ct).AsTask();
        await stream.Entered.Task.WaitAsync(ct);
        var rekey = io.InstallRekey(next, ct).AsTask();
        Assert.False(rekey.IsCompleted);
        stream.Resume.SetResult();
        await write;
        await rekey;
        await io.Send("new", [2], ct);

        var data = stream.Sent.ToArray();
        int len = Wire.U16(data);
        Assert.Equal(new byte[] { 1 }, peer.Decrypt(data.AsSpan(2, len)));
        peer.Install(next);
        Assert.Equal(new byte[] { 2 }, peer.Decrypt(data.AsSpan(2 + len + 2)));
    }

    [Fact(Timeout = 5000)]
    public async Task CancellationDuringWriteClosesTheAdvancedRecordStream()
    {
        using var stream = new PausedWriteStream([]) { Pause = true };
        using var io = new Transport(stream, null) { Records = new RecordLayer(new byte[16]) };
        await io.InstallRekey(new byte[36], TestContext.Current.CancellationToken);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var interrupted = io.Send("key", Messages.KeyEvent(0xffe1, true), cancel.Token).AsTask();
        await stream.Entered.Task.WaitAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => io.Send("key", Messages.KeyEvent(0xffe1, false),
            TestContext.Current.CancellationToken).AsTask());
    }
}
