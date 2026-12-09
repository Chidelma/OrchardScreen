using System.Security.Cryptography;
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
    [InlineData(PointerButtons.Middle | PointerButtons.Left, "05")]
    public void PointerEventsCarryButtonStateAndBigEndianPixelCoordinates(PointerButtons buttons, string mask)
    {
        Assert.Equal($"05{mask}1234FEDC", Convert.ToHexString(Messages.PointerEvent(0x1234, 0xfedc, buttons)));
    }

    [Theory]
    [InlineData(PointerButtons.ScrollLeft)]
    [InlineData(PointerButtons.ScrollRight)]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollUp)]
    public void LogicalScrollDirectionsCannotLeakIntoPhysicalPointerEvents(PointerButtons buttons)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Messages.PointerEvent(0, 0, buttons));
    }

    [Fact]
    public void EncryptedPointerUsesInstalledKeyAndModuloMicrosecondsAcrossRekey()
    {
        // Independent AES-128-ECB vectors. The auth key is all zero; the first content key is 00..0f.
        using var layer = new RecordLayer(new byte[16]);
        byte[] key = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        layer.Install(Convert.FromHexString("000000017ACA0FD9BCD6EC7C9F97466616E6A28266E94BD4EF8A2C3B884CFA59CA342B2E"));
        var message = layer.EncryptedPointerEvent(0x1234, 0xfedc, PointerButtons.Left, 1, 0x01020304);
        Assert.Equal("10036DF674109EA93382A562173030200359", Convert.ToHexString(message));
        using var aes = Aes.Create();
        aes.Key = key;
        Assert.Equal("00000000000001020304FF011234FEDC",
            Convert.ToHexString(aes.DecryptEcb(message.AsSpan(2), PaddingMode.None)));

        layer.EncryptedPointerEvent(0, 0, PointerButtons.Left, 1, 0xfffffff0);
        var nextKey = Convert.FromHexString("FFEEDDCCBBAA99887766554433221100");
        byte[] rekey = new byte[36];
        aes.EncryptEcb(nextKey, rekey.AsSpan(4), PaddingMode.None);
        aes.EncryptEcb(new byte[16], rekey.AsSpan(20), PaddingMode.None);
        layer.Install(rekey);
        var release = layer.EncryptedPointerEvent(700, 450, PointerButtons.None, 1, 0x20);
        aes.Key = nextKey;
        Assert.Equal("00000000000000000030FF0002BC01C2",
            Convert.ToHexString(aes.DecryptEcb(release.AsSpan(2), PaddingMode.None)));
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
            var input = Sent.ToArray().AsMemory(87); // Skip the cleartext prelude.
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

    [Fact(Timeout = 5000)]
    public async Task NamedDragAndSelectionStayOrderedBehindABusyWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        var layout = DisplayLayoutTests.LayoutB;
        byte[] bootstrap = Convert.FromHexString("000200012018000100FF00FF00FF100800000000000000000000000100000000000000000000044F");
        byte[] update = [.. Convert.FromHexString("000000010000000000000000000004510084"), .. DisplayLayoutTests.Payload(layout)];
        using var stream = new PausedWriteStream([.. bootstrap, .. rekey, .. peer.Encrypt(update)]);
        await using var session = new RfbSession(new("localhost", "fixture", Media: true));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        await session.ReadMessageAsync(ct);
        stream.Pause = true;
        var busy = session.SendKeyAsync(1, true, ct).AsTask();
        await stream.Entered.Task.WaitAsync(ct);
        // The painted picture used half the logical dimensions now reported by the Mac.
        var region = layout.SessionRegion(130, null) with { LogicalWidth = 960, LogicalHeight = 600 };
        var before = session.SendDragPointerAsync(480, 450, PointerButtons.Left, ct, region).AsTask();
        var select = session.SelectDisplayAsync(false, 130, ct).AsTask();
        var after = session.SendDragPointerAsync(480, 450, PointerButtons.None, ct, region).AsTask();
        stream.Resume.SetResult();
        await Task.WhenAll(busy, before, select, after);
        var records = stream.DecryptSent(peer).TakeLast(3).ToArray();
        Assert.Equal(Convert.ToHexString(Messages.SetDisplay(false, 130)), records[1]);
        using var aes = Aes.Create();
        aes.Key = wrap;
        aes.Key = aes.DecryptEcb(rekey.AsSpan(4, 16), PaddingMode.None);
        byte[] Pointer(string record) => aes.DecryptEcb(Convert.FromHexString(record).AsSpan(2), PaddingMode.None)[11..];
        Assert.Equal(Messages.PointerEvent(5760, 2400, PointerButtons.Left)[1..], Pointer(records[0]));
        Assert.Equal(Messages.PointerEvent(1920, 1800, PointerButtons.None)[1..], Pointer(records[2]));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 3840)]
    public async Task PresentedDisplayMapsPointerDragAndScrollOnTheWire(bool secondaryOnLeft, int offset)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] wrap = new byte[16], rekey = new byte[36];
        var payload = secondaryOnLeft ? FrameTests.LeftDisplayLayout() : FrameTests.CombinedLayout();
        using var peer = new RecordLayer(wrap);
        peer.Install(rekey);
        byte[] bootstrap = Convert.FromHexString("000200012018000100FF00FF00FF100800000000000000000000000100000000000000000000044F");
        byte[] update = [.. Convert.FromHexString("000000010000000000000000000004510084"), .. payload];
        using var stream = new PausedWriteStream([.. bootstrap, .. rekey, .. peer.Encrypt(update)]);
        await using var session = new RfbSession(new("localhost", "fixture", Media: true));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        await session.ReadMessageAsync(ct);
        var region = session.DesktopLayout.PresentedRegion((3412, 2132));
        Assert.Equal(81u, region.DisplayId);
        await session.SendPointerAsync(595, 1019, PointerButtons.None, ct, region);
        await session.SendPointerAsync(1265, 1147, PointerButtons.None, ct);
        await session.SendDragPointerAsync(595, 1019, PointerButtons.Left, ct, region);
        await session.SendScrollAsync(1705, 1019, PointerButtons.Left, 0, 1, ScrollUnit.Pixels, true, ct, region);
        var events = stream.DecryptSent(peer).TakeLast(7).ToArray();
        Assert.Equal($"0500{offset + 1190:X4}07F6", events[0]);
        Assert.Equal("050009E208F6", events[1]);
        using var aes = Aes.Create();
        aes.Key = wrap;
        aes.Key = aes.DecryptEcb(rekey.AsSpan(4, 16), PaddingMode.None);
        var drag = aes.DecryptEcb(Convert.FromHexString(events[2]).AsSpan(2), PaddingMode.None);
        Assert.Equal($"01{offset + 1190:X4}07F6", Convert.ToHexString(drag.AsSpan(11)));
        Assert.Equal(Convert.ToHexString(Messages.ScrollEvent(offset + 3410, 2038, 0, 1, true, continuous: true)), events[3]);
        Assert.Equal(new[] { $"0501{offset + 3410:X4}07F6", $"0501{offset + 3408:X4}07F6", $"0501{offset + 3410:X4}07F6" }, events[4..]);
    }

    [Theory(Timeout = 5000)]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollDown, false, 10, 20, 256, 256, 0, -2, "")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollDown, true, 10, 20, 256, 256, 0, -2, "01@10,20 01@11,20 01@10,20")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollUp, true, 255, 0, 256, 256, 0, 2, "01@255,0 01@254,0 01@255,0")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollRight, true, 0, 1, 1, 2, -2, 0, "01@0,1 01@0,0 01@0,1")]
    [InlineData(PointerButtons.Left | PointerButtons.ScrollDown, true, 0, 0, 1, 1, 0, -2, "")]
    [InlineData(PointerButtons.ScrollLeft, false, 10, 20, 256, 256, 2, 0, "")]
    [InlineData(PointerButtons.Right | PointerButtons.ScrollDown, true, 10, 20, 256, 256, 0, -2, "")]
    public async Task WheelBatchEndsAtTheRealPointerBeforeItsRelease(PointerButtons buttons, bool refresh,
        int x, int y, int width, int height, int quartzX, int quartzY, string drag)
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
        await session.SendScrollAsync(x, y, PointerButtons.Left, 0, 0, ScrollUnit.Lines, refresh, ct);
        Assert.Equal(writes, stream.Writes);
        await session.SendScrollAsync(x, y, buttons, 2, refresh, ct);
        Assert.Equal(writes + 1, stream.Writes);
        var held = buttons & (PointerButtons.Left | PointerButtons.Right | PointerButtons.Middle);
        await session.SendScrollAsync(x, y, held, -quartzX, quartzY, ScrollUnit.Lines, refresh, ct);
        Assert.Equal(writes + 2, stream.Writes);
        await session.SendPointerAsync(x, y, PointerButtons.None, ct);

        var input = stream.DecryptSent(peer).Skip(4).ToArray();
        Assert.Equal(Convert.ToHexString(Messages.ScrollEvent(x, y, quartzX, quartzY, pixels: true)), input[0]);
        // The legacy mask overload establishes the complete button state even without a drag.
        string legacyPointers = drag.Length == 0 ? $"{(byte)held:X2}@{x},{y}" : drag;
        int next = 1 + legacyPointers.Split(' ').Length;
        // A discrete scroll animates after the drag motion in Chrome. The equivalent precise
        // distance must already have taken effect when the selection endpoint is refreshed.
        bool continuousDrag = refresh && held == PointerButtons.Left;
        int scale = continuousDrag ? 10 : 1;
        Assert.Equal(Convert.ToHexString(Messages.ScrollEvent(x, y, quartzX * scale, quartzY * scale, continuousDrag)), input[next]);
        static string Pointer(string m)
        {
            Assert.StartsWith("05", m);
            return $"{m[2..4]}@{Convert.ToInt32(m[4..8], 16)},{Convert.ToInt32(m[8..12], 16)}";
        }
        Assert.Equal(legacyPointers, string.Join(" ", input[1..next].Select(Pointer)));
        Assert.Equal($"{drag} 00@{x},{y}".TrimStart(), string.Join(" ", input[(next + 1)..].Select(Pointer)));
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

        Assert.Equal((1920, 1080), session.DesktopLayout.FramebufferRegion.LogicalSize);
        (int Width, int Height)? sizeAtLayout = null;
        session.LayoutChanged += _ => sizeAtLayout = session.DesktopLayout.FramebufferRegion.LogicalSize;
        await session.SendPointerAsync(1919, 1079, PointerButtons.Left, ct);
        await session.SendScrollAsync(1919, 1079, PointerButtons.ScrollDown, 1, ct);

        await session.ReadMessageAsync(ct);
        Assert.Equal((1532, 904), sizeAtLayout);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendPointerAsync(1532, 0, PointerButtons.None, ct); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.SendScrollAsync(0, 904, PointerButtons.ScrollDown, 1, ct); });
        await session.SendPointerAsync(x, y, PointerButtons.None, ct);
        await session.SendScrollAsync(x, y, PointerButtons.Left | PointerButtons.ScrollDown, 1, true, ct);
        await session.SendScrollAsync(x, y, PointerButtons.None, 3, -1, ScrollUnit.Lines, ct: ct);
        await session.SendPointerAsync(x, y, PointerButtons.Left | PointerButtons.ScrollRight | PointerButtons.ScrollUp, ct);
        string position = $"{wireX:X4}{wireY:X4}";
        static string Scroll(int x, int y, int dx, int dy, bool pixels) =>
            Convert.ToHexString(Messages.ScrollEvent(x, y, dx, dy, pixels));
        var inputs = stream.DecryptSent(peer).Where(m => m.StartsWith("05", StringComparison.Ordinal) ||
            m.StartsWith("17", StringComparison.Ordinal));
        Assert.Equal(["05010EFE086E", Scroll(3838, 2158, 0, -1, true), "05000EFE086E", "0500" + position,
            Scroll(wireX, wireY, 0, -1, true), "0501" + position, $"0501{adjacentWireX:X4}{wireY:X4}", "0501" + position,
            Scroll(wireX, wireY, -3, -1, false), "0501" + position, Scroll(wireX, wireY, -1, 1, true)], inputs);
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
    public async Task QueuedEncryptedPointerUsesTheRekeyThatPrecedesItOnTheWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stream = new PausedWriteStream([]) { Pause = true };
        using var io = new Transport(stream, null) { Records = new RecordLayer(new byte[16]) };
        using var peer = new RecordLayer(new byte[16]);
        using var aes = Aes.Create();
        byte[] initial = new byte[36];
        aes.Key = new byte[16];
        aes.Key = aes.DecryptEcb(initial.AsSpan(4, 16), PaddingMode.None);
        peer.Install(initial);
        await io.InstallRekey(initial, ct);
        var old = io.SendEncryptedPointer(2, 4, PointerButtons.None, ct).AsTask();
        await stream.Entered.Task.WaitAsync(ct);

        byte[] nextKey = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        byte[] next = new byte[36];
        aes.EncryptEcb(nextKey, next.AsSpan(4), PaddingMode.None);
        aes.EncryptEcb(new byte[16], next.AsSpan(20), PaddingMode.None);
        var rekey = io.InstallRekey(next, ct).AsTask();
        var pending = io.SendEncryptedPointer(6, 8, PointerButtons.Left, ct).AsTask();
        Assert.False(rekey.IsCompleted);
        Assert.False(pending.IsCompleted);
        stream.Resume.SetResult();
        await Task.WhenAll(old, rekey, pending);

        var data = stream.Sent.ToArray();
        int firstLength = Wire.U16(data);
        var before = peer.Decrypt(data.AsSpan(2, firstLength));
        Assert.Equal("FF0000020004", Convert.ToHexString(aes.DecryptEcb(before.AsSpan(2), PaddingMode.None)[10..]));
        peer.Install(next);
        aes.Key = nextKey;
        var after = peer.Decrypt(data.AsSpan(2 + firstLength + 2));
        Assert.Equal("FF0100060008", Convert.ToHexString(aes.DecryptEcb(after.AsSpan(2), PaddingMode.None)[10..]));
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
