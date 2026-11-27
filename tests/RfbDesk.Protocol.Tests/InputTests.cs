using RfbDesk.Protocol;

namespace RfbDesk.Protocol.Tests;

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
    }

    [Fact(Timeout = 5000)]
    public async Task ScrollStepsAlternatePressAndReleaseInOneWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        byte[] bootstrap = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        using var stream = new PausedWriteStream([.. bootstrap, .. rekey]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendScrollAsync(0, 0, PointerButtons.ScrollUp, 0, ct); });

        int writes = stream.Writes;
        await session.SendScrollAsync(10, 20, PointerButtons.Left | PointerButtons.ScrollDown, 3, ct);
        Assert.Equal(writes + 1, stream.Writes);

        var input = stream.Sent.ToArray().AsMemory(21);
        var messages = new List<string>();
        while (!input.IsEmpty)
        {
            int len = Wire.U16(input.Span);
            messages.Add(Convert.ToHexString(peer.Decrypt(input.Span.Slice(2, len))));
            input = input[(2 + len)..];
        }
        Assert.Equal(Enumerable.Repeat<string[]>(["0511000A0014", "0501000A0014"], 3).SelectMany(m => m), messages[^6..]);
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
        await using var session = new RfbSession(new("localhost", "fixture"));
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
        var input = stream.Sent.ToArray().AsMemory(21);
        var messages = new List<string>();
        while (!input.IsEmpty)
        {
            int len = Wire.U16(input.Span);
            messages.Add(Convert.ToHexString(peer.Decrypt(input.Span.Slice(2, len))));
            input = input[(2 + len)..];
        }
        messages.RemoveRange(0, 4);
        Assert.Equal("040100000000FFE1", messages[0]);
        int layout = messages.IndexOf("09000001FFFFFFFF0000000001000100");
        Assert.InRange(layout, 1, messages.Count - 2);
        const string fullRequest = "03000000000001000100";
        Assert.Equal(fullRequest, messages[layout + 1]);
        Assert.Equal(2, messages.Count(m => m == fullRequest)); // layout and first DeviceInfo
        foreach (int i in Enumerable.Range(0, producers))
        {
            string expected = i % 2 == 0 ? $"04000000{i:X8}" : $"0500{i:X4}{i + 1:X4}";
            Assert.Contains(expected, messages);
        }
        Assert.Equal(1 + producers + 3, messages.Count);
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
