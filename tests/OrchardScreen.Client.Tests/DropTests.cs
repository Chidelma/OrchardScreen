using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using OrchardScreen.Cli;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class DropTests
{
    [Fact]
    public void ClipboardPreservesOneItemWithTaggedFlavors()
    {
        PasteboardItem[] flavors = [
            new("public.file-url", "file:///OrchardScreenProbe/a%20b.txt"u8.ToArray())
                { Tags = [("com.apple.ostype", "furl"), ("com.apple.nspboard-type", "URL")] },
            new(PasteboardTypes.Utf8Text, "说明"u8.ToArray())];
        var message = Pasteboard.Message(flavors);
        byte[] archive = Pasteboard.Build(flavors);
        Assert.Equal("1F00000000000000", Convert.ToHexString(message[..8]));
        Assert.Equal((uint)archive.Length, Wire.U32(message, 8));
        Assert.Equal((uint)(message.Length - 16), Wire.U32(message, 12));
        Assert.Equal(2u, Wire.U32(archive));
        var decoded = Pasteboard.Decode(message[1..16], message[16..]).Items.Single();
        Assert.Equal(2, decoded.Count);
        for (int i = 0; i < flavors.Length; i++)
        {
            Assert.Equal(flavors[i].Type, decoded[i].Type);
            Assert.Equal(flavors[i].Tags.ToArray(), decoded[i].Tags.ToArray());
            Assert.Equal(flavors[i].Data, decoded[i].Data);
        }
        Assert.Equal("20000000000000070000000000000000", Convert.ToHexString(Pasteboard.CancelDrop(7)));
    }

    [Fact]
    public void FileCopyUsesIndependentIdAndByteCountedNames()
    {
        const uint id = 1;
        Assert.Equal("22000000000F000100660000000100000003616263", Convert.ToHexString(FileCopy.Data(id, "abc"u8)));
        Assert.Equal("2200000000080001000500000001", Convert.ToHexString(FileCopy.Stop(id)));
        Assert.Equal("22000000000C000100680000000100000000", Convert.ToHexString(FileCopy.End(id)));
        Assert.Equal("2200000000170001000200000001000000000000000000042FE79BAE00",
            Convert.ToHexString(FileCopy.StartReceive(id, "/目")));
        const long size = (1L << 32) + 12;
        var summary = FileCopy.ItemInfo(id, false, size, 1, 0);
        Assert.Equal(60u, Wire.U32(summary, 2));
        Assert.Equal(1u, Wire.U32(summary, 14));
        Assert.Equal((ulong)size, Wire.U64(summary.AsSpan(0x16)));
        var item = FileCopy.NewItem(id, new(0, "名", false, size, null, null, null, null, null, null), size);
        Assert.Equal(116u, Wire.U32(item, 2));
        Assert.Equal(122, item.Length);
        Assert.Equal((byte)1, item[14]);
        Assert.Equal(0ul, Wire.U64(item.AsSpan(0x30)));
        Assert.Equal((ulong)size, Wire.U64(item.AsSpan(0x38)));
        Assert.All(item[0x40..0x6c], b => Assert.Equal((byte)0, b));
        Assert.Equal("01A40000000000030000E5908D00", Convert.ToHexString(item[0x6c..]));
    }

    [Fact]
    public void ReceiverStatusHasSignedErrorAndNetworkOrderDouble()
    {
        var done = DropReply.Parse(Convert.FromHexString("220000000010000100C800000005FF920003E5908D00"));
        Assert.Equal(5u, done.SessionId);
        Assert.Equal((short)-110, done.Error);
        Assert.Equal("名", done.FinalName);
        var status = DropReply.Parse(Convert.FromHexString("2200000000100001012C000000053FD0000000000000"));
        Assert.Equal(0.25, status.Progress);
    }

    [Fact]
    public void IncomingSizesUseTheViewerLimits()
    {
        Assert.True(DropReply.Fits([0x1e], 1023));
        Assert.False(DropReply.Fits([0x1e], 1024));
        byte[] drag = new byte[16];
        drag[0] = 0x20;
        const uint limit = 100u << 20;
        Wire.Put32(drag, 8, limit - 1);
        Assert.True(DropReply.Fits(drag, limit - 1));
        Assert.False(DropReply.Fits(drag, limit));
        Wire.Put32(drag, 8, limit);
        Assert.False(DropReply.Fits(drag, 1));
        Assert.True(DropReply.Fits([0x22], 0x400000));
        Assert.False(DropReply.Fits([0x22], 0x400001));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerCommandsRequireApplePrefixAndUseMsbFirst(bool apple)
    {
        byte[] name = apple ? Convert.FromHexString("000000000052BFF6E72FEC00000000000000000000007368656E")
            : "0123456789普通服务器-with-a-long-name"u8.ToArray();
        byte[] init = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000");
        Wire.Put32(init, 20, (uint)name.Length);
        byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");
        using var stream = new InboundStream([..init, ..name, ..rekeyHeader, ..new byte[36]]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(new byte[16]), TestContext.Current.CancellationToken);
        Assert.Equal(apple, session.HasApplePrefix);
        Assert.Equal(apple, session.CanReceiveFiles);
        Assert.Equal(apple, session.ServerCommandSupported(0x0e));
        Assert.False(session.ServerCommandSupported(0x0f));
        Assert.False(session.ServerCommandSupported(0x80));
    }

    [Theory]
    [InlineData(true, 22, 0xa0, true)]
    [InlineData(false, 21, 0xa0, false)]
    [InlineData(false, 22, 0x20, false)]
    [InlineData(false, 22, 0x80, false)]
    public async Task ReaderConsumesWholeDropMessagesAndKeepsRecordAlignment(bool subscribe, int nameLength, byte mask, bool supported)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] rekey = new byte[36];
        using var peer = new RecordLayer(new byte[16]);
        peer.Install(rekey);
        byte[] name = new byte[nameLength];
        name[10] = mask;
        byte[] init = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000005");
        Wire.Put32(init, 20, (uint)nameLength);
        byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");
        byte[] path = Convert.FromHexString("1E00000000000007000000042FE79BAE");
        var drag = Pasteboard.DropEvent(8, [new("abc", false)]);
        var copy = FileCopy.Data(9, "abc"u8);
        byte[] tooLong = new byte[12 + 1024];
        tooLong[0] = 0x1e;
        Wire.Put32(tooLong, 8, 1024);
        byte[] badDrag = Convert.FromHexString("20000000000000010640000000000002ABCD");
        byte[] shortCopy = Convert.FromHexString("220000000002FFFF");
        byte[] badDone = Convert.FromHexString("220000000008000100C8000000FF");
        using var stream = new InboundStream([..init, ..name, ..rekeyHeader, ..rekey,
            ..peer.Encrypt([..tooLong, ..path, ..drag[..3]]), ..peer.Encrypt([..drag[3..], ..copy[..8]]),
            ..peer.Encrypt([..copy[8..], ..badDrag, ..shortCopy, ..badDone, 2])]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(new byte[16]), ct);
        Assert.Equal(name, session.ServerNameField.ToArray());
        Assert.Equal(supported, session.CanReceiveFiles);
        List<(uint, string)> targets = [];
        session.DropTargetReceived += (id, directory) => targets.Add((id, directory));
        List<DropReply> replies = [];
        List<string> log = [];
        session.Log += log.Add;
        if (subscribe) session.DropReceived += replies.Add;
        for (int i = 0; i < 8; i++) await session.ReadMessageAsync(ct);
        Assert.Equal(1, session.Counts["message 0x02"]);
        Assert.Equal([(7u, "/目")], targets);
        Assert.Contains(log, line => line.Contains("0x1e length=1036"));
        Assert.Contains(log, line => line.Contains("0x20 length=18"));
        Assert.Contains(log, line => line.Contains("0x22 length=8"));
        if (subscribe)
        {
            Assert.Equal([path, drag, copy], replies.Select(r => r.Bytes).ToArray());
            Assert.Equal(7u, replies[0].SessionId);
            Assert.Equal("/目", replies[0].Directory);
            Assert.Contains(log, line => line.Contains("Invalid FileCopy command 200"));
        }
        else Assert.Empty(replies);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProbeDragsAndUploadsOrReleasesOnInterrupt(bool interrupt, bool encryptedPointer)
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var fixture = new ProbePeer();
        await fixture.Initialize(ct);
        var session = fixture.Session;
        var stream = fixture.Stream;
        var peer = fixture.Records;
        Task<byte[]> Next() => fixture.Next(ct);
        using var aes = Aes.Create();
        aes.Key = new byte[16];
        aes.Key = aes.DecryptEcb(new byte[16], PaddingMode.None);
        void CheckPointer(byte[] packet, int logicalX, PointerButtons mask, int clicks)
        {
            byte[] expected = Messages.PointerEvent(2 * logicalX, 2, mask);
            if (encryptedPointer)
            {
                Assert.Equal((byte)0x10, packet[0]);
                Assert.Equal((byte)(1 | clicks << 1), packet[1]);
                byte[] plain = aes.DecryptEcb(packet.AsSpan(2), PaddingMode.None);
                Assert.Equal((byte)0xff, plain[10]);
                Assert.Equal(expected[1..], plain[11..]);
            }
            else Assert.Equal(expected, packet);
        }
        string path = Path.Combine(Path.GetTempPath(), $"drop {Guid.NewGuid():N}.txt");
        byte[] contents = new byte[FileCopy.ChunkSize + 3];
        new Random(7).NextBytes(contents);
        await File.WriteAllBytesAsync(path, contents, ct);
        DirectoryInfo? folder = !interrupt && encryptedPointer ? Directory.CreateTempSubdirectory("drop-folder-") : null;
        try
        {
            string[] paths = folder == null ? [path] : [path, folder.FullName];
            var probe = new DropProbe(paths, (0, 1), (1, 1), encryptedPointer).Run(session, cancel.Token, fixture.Safety);
            Assert.Equal((byte)3, (await Next())[0]); // incremental frame request
            CheckPointer(await Next(), 0, PointerButtons.None, 0);
            byte[] start = await Next();
            uint dragId = Wire.U32(start, 4);
            Assert.NotEqual(0u, dragId);
            if (folder == null)
            {
                var flavor = Assert.Single(Pasteboard.Decode(start[1..16], start[16..]).Items.Single());
                Assert.Equal("file:///OrchardScreen/0/" + Uri.EscapeDataString(Path.GetFileName(path)),
                    System.Text.Encoding.UTF8.GetString(flavor.Data));
                Assert.Equal(("com.apple.ostype", "furl"), Assert.Single(flavor.Tags));
            }
            else Assert.Equal(Pasteboard.DropEvent(dragId, [new(Path.GetFileName(path), false), new(folder.Name, true)]), start);
            CheckPointer(await Next(), 0, PointerButtons.Left, 1);
            if (interrupt)
            {
                await cancel.CancelAsync();
                byte[] packet = await Next();
                int lastX = 0;
                int moves = 0;
                while (packet[0] != 0x20)
                {
                    lastX = Math.Min(++moves, 10) / 10;
                    CheckPointer(packet, lastX, moves > 10 ? PointerButtons.None : PointerButtons.Left, 1);
                    packet = await Next();
                }
                Assert.Equal(Pasteboard.CancelDrop(dragId), packet);
                CheckPointer(await Next(), lastX, PointerButtons.None, 1);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
                return;
            }
            for (int i = 1; i <= 10; i++)
                CheckPointer(await Next(), i / 10, PointerButtons.Left, 1);
            CheckPointer(await Next(), 1, PointerButtons.None, 1);
            string directory = fixture.WireDirectory;
            var destination = new byte[12 + System.Text.Encoding.UTF8.GetByteCount(directory)];
            destination[0] = 0x1e;
            Wire.Put32(destination, 8, (uint)destination.Length - 12);
            System.Text.Encoding.UTF8.GetBytes(directory, destination.AsSpan(12));
            await stream.WriteAsync(peer.Encrypt(destination), ct); // wrong drag ID
            Wire.Put32(destination, 4, dragId);
            await stream.WriteAsync(peer.Encrypt(destination), ct);
            byte[] receive = await Next();
            uint id = Wire.U32(receive, 10);
            Assert.Equal(FileCopy.StartReceive(id, directory), receive);
            Assert.Equal(FileCopy.ItemInfo(id, false, contents.Length, 1, 0), await Next());
            var item = await Next();
            Assert.Equal((ushort)101, Wire.U16(item, 8));
            Assert.Equal((ulong)contents.Length, Wire.U64(item.AsSpan(0x38)));
            Assert.NotEqual(0ul, Wire.U64(item.AsSpan(0x48)));
            Assert.Equal(item[0x48..0x50], item[0x50..0x58]);
            Assert.Equal(0ul, Wire.U64(item.AsSpan(0x60)));
            Assert.Equal(Path.GetFileName(path), System.Text.Encoding.UTF8.GetString(item[0x76..^1]));
            Assert.Equal(FileCopy.Data(id, contents.AsSpan(0, FileCopy.ChunkSize)), await Next());
            Assert.Equal(FileCopy.Data(id, contents.AsSpan(FileCopy.ChunkSize)), await Next());
            Assert.Equal(FileCopy.End(id), await Next());
            byte[] result = Convert.FromHexString("22000000000D000100C8000000000000000000");
            Wire.Put16(result, 14, 1);
            await stream.WriteAsync(peer.Encrypt(result), ct); // unrelated failure
            Wire.Put32(result, 10, id);
            Wire.Put16(result, 14, 0);
            File.Copy(path, Path.Combine(fixture.Root, Path.GetFileName(path)));
            await stream.WriteAsync(peer.Encrypt(result), ct);
            if (folder != null)
            {
                var second = await Next();
                uint folderId = Wire.U32(second, 10);
                Assert.NotEqual(id, folderId);
                Assert.Equal(FileCopy.StartReceive(folderId, directory), second);
                Assert.Equal(FileCopy.ItemInfo(folderId, true, 0, 0, 1), await Next());
                var emptyFolder = await Next();
                Assert.Equal(2, emptyFolder[14]);
                Assert.Equal(folder.Name, System.Text.Encoding.UTF8.GetString(emptyFolder[0x76..^1]));
                Assert.Equal(FileCopy.End(folderId), await Next());
                Directory.CreateDirectory(Path.Combine(fixture.Root, folder.Name));
                Wire.Put32(result, 10, folderId);
                await stream.WriteAsync(peer.Encrypt(result), ct);
            }
            Assert.Equal(0, await probe);
            Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Root));
        }
        finally { File.Delete(path); folder?.Delete(); }
    }

    private sealed class InboundStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }
}


// The peer speaks the Mac wire protocol. Its local filesystem is a private fixture on every OS.
internal sealed class ProbePeer : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private TcpClient server = null!;
    internal RfbSession Session { get; } = new(new("localhost", "fixture", LogicalWidth: 2, LogicalHeight: 2, RenderWidth: 4, RenderHeight: 4));
    internal RecordLayer Records { get; } = new(new byte[16]);
    internal NetworkStream Stream => server.GetStream();
    internal int Available => server.Available;
    private readonly DirectoryInfo sandbox = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, $"drop-{Guid.NewGuid():N}"));
    internal string Root { get; }
    internal ProbePeer() => Root = sandbox.CreateSubdirectory("OrchardScreenDropTest").FullName;
    internal string WireDirectory => "/" + Path.GetRelativePath(Path.GetPathRoot(Root)!, Root).Replace(Path.DirectorySeparatorChar, '/');
    internal DropSafety Safety => new(Root, _ => Task.FromResult(61d));

    internal async Task Initialize(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        server = await listener.AcceptTcpClientAsync(ct);
        byte[] rekey = new byte[36];
        Records.Install(rekey);
        byte[] bootstrap = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000000" +
            "0000000100000000000000000000044F");
        await Stream.WriteAsync((byte[])[..bootstrap, ..rekey], ct);
        await Session.Initialize(new Transport(client.GetStream(), null), new RecordLayer(new byte[16]), ct);
        await Stream.ReadExactlyAsync(new byte[87], ct);
        for (int i = 0; i < 4; i++) await Next(ct);
        byte[] frame = Convert.FromHexString("000000010000000000020001000000003322110066554400");
        await Stream.WriteAsync(Records.Encrypt(frame), ct);
    }

    internal async Task<byte[]> Next(CancellationToken ct)
    {
        byte[] prefix = await Type33Server.Read(Stream, 2, ct);
        return Records.Decrypt(await Type33Server.Read(Stream, Wire.U16(prefix), ct));
    }

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        Records.Dispose();
        server?.Dispose();
        client.Dispose();
        sandbox.Delete(true);
    }
}
