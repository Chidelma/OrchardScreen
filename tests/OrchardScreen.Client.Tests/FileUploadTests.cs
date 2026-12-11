using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class FileUploadTests
{
    [Fact]
    public void DragArchiveHasOneTaggedItemPerPathAndNoOuterCount()
    {
        var packet = Pasteboard.DropEvent(0xabcd, [new("a #%?.txt", false), new("图 片", true)]);
        Assert.Equal("200000000000ABCD", Convert.ToHexString(packet[..8]));
        Assert.Equal((uint)packet.Length - 16, Wire.U32(packet, 12));
        using var zip = new ZLibStream(new MemoryStream(packet[16..]), CompressionMode.Decompress);
        using var archive = new MemoryStream();
        zip.CopyTo(archive);
        Assert.Equal((uint)archive.Length, Wire.U32(packet, 8));

        using var expected = new MemoryStream();
        void Word(int n)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(b, n);
            expected.Write(b);
        }
        void Blob(string s) { var bytes = Encoding.UTF8.GetBytes(s); Word(bytes.Length); expected.Write(bytes); }
        foreach (var uri in new[] { "file:///OrchardScreen/0/a%20%23%25%3F.txt", "file:///OrchardScreen/1/%E5%9B%BE%20%E7%89%87/" })
        {
            Word(1); Blob("public.file-url"); Word(0); Word(1);
            Blob("com.apple.ostype"); Blob("furl"); Blob(uri);
        }
        Assert.Equal(expected.ToArray(), archive.ToArray());
        Assert.Throws<ArgumentException>(() => Pasteboard.DropEvent(1, []));
        Assert.Throws<ArgumentException>(() => Pasteboard.DropEvent(1, [new("../a", false)]));
    }

    [Theory]
    [InlineData("1903-12-31T23:59:59Z", "0000000000000000")]
    [InlineData("1904-01-01T00:00:00Z", "0000000000000000")]
    [InlineData("1904-01-01T02:00:01.5000000+02:00", "0000000000017FFF")]
    [InlineData("1970-01-01T00:00:00Z", "00007C25B0800000")]
    [InlineData("2040-02-06T06:28:16Z", "0001000000000000")]
    public void FileCatalogDateUsesUtcAndCarbonFraction(string date, string expected)
    {
        var bytes = new byte[8];
        FileCopy.PutCatalogTime(bytes, DateTimeOffset.Parse(date, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(expected, Convert.ToHexString(bytes));
    }

    private static UploadEntry File(string name, int depth, long size, Func<Stream> open) =>
        new(depth, name, false, size, null, null, null, null, null, open);

    private static DropReply Done(uint id = 9, short error = 0)
    {
        var bytes = Convert.FromHexString("220000000010000100C800000000000000036E657700");
        Wire.Put32(bytes, 10, id);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(14), error);
        return DropReply.Parse(bytes);
    }

    private sealed class Peer
    {
        internal List<byte[]> Packets { get; } = [];
        internal FileUpload Upload { get; }
        internal Action<ushort>? OnWrite;
        internal Peer(int timeoutMs = 1000)
        {
            Upload = new(9, Write, TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(100));
        }
        private ValueTask Write(byte[] packet)
        {
            Packets.Add(packet);
            OnWrite?.Invoke(Wire.U16(packet, 8));
            return ValueTask.CompletedTask;
        }
        internal ushort[] Commands => Packets.Select(p => Wire.U16(p, 8)).ToArray();
    }

    [Fact]
    public async Task UploadUsesHandleLengthDirectoryCountsAndSeparateBlocks()
    {
        var peer = new Peer();
        peer.OnWrite = cmd => { if (cmd == 104) peer.Upload.Receive(Done()); };
        var time = DateTimeOffset.UnixEpoch.AddSeconds(10);
        byte[] data = new byte[32769];
        data[^1] = 99;
        List<UploadProgress> progress = [];
        var result = await peer.Upload.Run("/drop", [
            new(0, "root", true, 0, time, time.AddSeconds(1), time.AddSeconds(2), time.AddSeconds(3), null, null),
            new(1, "empty", true, 0, null, null, null, null, null, null),
            File("file", 1, 32768, () => new MemoryStream(data))], progress.Add, TestContext.Current.CancellationToken);
        Assert.Equal(UploadStatus.Success, result.Status);
        Assert.Equal("new", result.FinalName);
        Assert.Equal<ushort>([2, 100, 101, 101, 101, 102, 102, 104], peer.Commands);
        var stats = peer.Packets[1];
        Assert.Equal(0u, Wire.U32(stats, 14));
        Assert.Equal(32768ul, Wire.U64(stats.AsSpan(0x16)));
        Assert.Equal(1ul, Wire.U64(stats.AsSpan(0x26)));
        Assert.Equal(0ul, Wire.U64(stats.AsSpan(0x2e)));
        Assert.Equal(2ul, Wire.U64(stats.AsSpan(0x36)));
        var dir = peer.Packets[2];
        Assert.Equal(2, dir[14]);
        Assert.Equal(0ul, Wire.U64(dir.AsSpan(0x38)));
        Assert.Equal(0x1ed, Wire.U16(dir, 0x6c));
        Assert.Equal("00007C25B08A000000007C25B08B000000007C25B08C000000007C25B08D00000000000000000000",
            Convert.ToHexString(dir[0x40..0x68]));
        Assert.Equal(1, Wire.U16(peer.Packets[3], 0x6a));
        Assert.Equal(32769ul, Wire.U64(peer.Packets[4].AsSpan(0x38)));
        Assert.Equal(32768u, Wire.U32(peer.Packets[5], 14));
        Assert.Equal(FileCopy.Data(9, [99]), peer.Packets[6]);
        Assert.Equal(new UploadProgress(32769, 32769), progress[^1]);
    }

    private sealed class ShortStream() : MemoryStream(new byte[8]) { public override long Length => 10; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceReadFailureAbortsOnlyItsCopy(bool openFails)
    {
        var peer = new Peer();
        peer.OnWrite = cmd => { if (cmd == 5) peer.Upload.Receive(Done(error: -128)); };
        var result = await peer.Upload.Run("/drop", [File("a", 0, 8, () =>
            openFails ? throw new UnauthorizedAccessException("unreadable") : new ShortStream())], null, TestContext.Current.CancellationToken);
        Assert.Equal(UploadStatus.LocalError, result.Status);
        Assert.NotEmpty(result.Detail!);
        Assert.Equal<ushort>(openFails ? [2, 100, 5] : [2, 100, 101, 5], peer.Commands);
    }

    [Fact]
    public async Task SuccessfulDoneAfterEndWinsOverCancel()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var peer = new Peer();
        peer.OnWrite = cmd =>
        {
            if (cmd == 104) cancel.Cancel();
            if (cmd == 5) peer.Upload.Receive(Done());
        };
        var result = await peer.Upload.Run("/drop", [File("a", 0, 0, () => new MemoryStream())], null, cancel.Token);
        Assert.Equal((UploadStatus.Success, "new"), (result.Status, result.FinalName));
    }

    [Fact]
    public async Task CancelBetweenBlocksStopsAndWaitsForMatching200()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var peer = new Peer();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.OnWrite = cmd => { if (cmd == 102) cancel.Cancel(); if (cmd == 5) stopping.SetResult(); };
        var run = peer.Upload.Run("/drop", [File("a", 0, 90000, () => new MemoryStream(new byte[90000]))], null, cancel.Token);
        await stopping.Task.WaitAsync(TestContext.Current.CancellationToken);
        peer.Upload.Receive(Done(10));
        Assert.False(run.IsCompleted);
        peer.Upload.Receive(Done(error: -128));
        var cancelled = await run;
        Assert.Equal(UploadStatus.Cancelled, cancelled.Status);
        Assert.Equal("new", cancelled.FinalName);
        Assert.Equal<ushort>([2, 100, 101, 102, 5], peer.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyMacErrorAndTimeoutHaveDistinctResults(bool timeout)
    {
        var peer = new Peer(40);
        peer.OnWrite = cmd =>
        {
            if (cmd == 2 && !timeout) peer.Upload.Receive(Done(error: -50));
            if (cmd == 5) peer.Upload.Receive(Done(error: -128));
        };
        var result = await peer.Upload.Run("/drop", [File("a", 0, 0, () => new MemoryStream())], null, TestContext.Current.CancellationToken);
        Assert.Equal(timeout ? UploadStatus.TimedOut : UploadStatus.MacError, result.Status);
        if (timeout) Assert.Equal("new", result.FinalName);
        if (!timeout) Assert.Equal((short)-50, result.MacError);
        Assert.Equal<ushort>(timeout ? [2, 100, 101, 104, 5] : [2], peer.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyMatchingDoneOrDisconnectFinishesWait(bool disconnect)
    {
        var peer = new Peer();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.OnWrite = cmd => { if (cmd == 104) waiting.SetResult(); };
        var ct = TestContext.Current.CancellationToken;
        var run = peer.Upload.Run("/drop", [File("a", 0, 0, () => new MemoryStream())], null, ct);
        await waiting.Task.WaitAsync(ct);
        peer.Upload.Receive(DropReply.Parse(Convert.FromHexString("2200000000100001012C000000093FF0000000000000")));
        peer.Upload.Receive(Done(7));
        Assert.False(run.IsCompleted);
        if (disconnect) peer.Upload.Disconnect(); else peer.Upload.Receive(Done(error: -54));
        var result = await run;
        Assert.Equal(disconnect ? UploadStatus.Disconnected : UploadStatus.MacError, result.Status);
        Assert.Equal<ushort>([2, 100, 101, 104], peer.Commands);
    }
}
