using System.IO.Compression;
using System.Text;

namespace OrchardScreen.Client;

/// <summary>One pasteboard flavor: a uniform type identifier and its bytes.</summary>
public sealed record PasteboardItem(string Type, byte[] Data)
{
    internal IReadOnlyList<(string Name, string Value)> Tags { get; init; } = [];
}

/// <summary>A clipboard archive preserves item boundaries. Each item contains its alternative flavors.</summary>
public sealed record ClipboardMessage(byte Flags, uint RequestId, IReadOnlyList<IReadOnlyList<PasteboardItem>> Items)
{
    public bool IsPromise => (Flags & 1) != 0;
}

/// <summary>A single reply to one Mac paste request. Only valid for the declaration that received it.</summary>
public delegate Task ClipboardReply(IReadOnlyList<PasteboardItem> flavors, CancellationToken cancellationToken);

public delegate Task ClipboardDemand(ClipboardReply reply, CancellationToken expires);

public static class PasteboardTypes
{
    public const string Utf8Text = "public.utf8-plain-text", Utf16Text = "public.utf16-plain-text",
        Html = "public.html", Png = "public.png", Tiff = "public.tiff",
        Concealed = "org.nspasteboard.ConcealedType";
}

// ClipboardSend (0x1f) in both directions: a 16-byte header, then one zlib stream per message.
// Live Mac: each fetch reply starts a new stream; Finder file copies arrive as zero items;
// item aliases are optional on input, and the Mac drops a client's ConcealedType marker.
internal static class Pasteboard
{
    internal const int MaxCompressed = 64 << 20, MaxArchive = 256 << 20;

    internal static IReadOnlyList<IReadOnlyList<PasteboardItem>> Parse(ReadOnlySpan<byte> archive)
    {
        var fields = new Fields(archive);
        var items = new List<IReadOnlyList<PasteboardItem>>();
        while (!fields.IsEmpty) items.Add(ReadItem(ref fields));
        return items;
    }

    private static IReadOnlyList<PasteboardItem> ReadItem(ref Fields fields)
    {
        uint count = fields.Dword();
        var items = new List<PasteboardItem>();
        for (uint i = 0; i < count; i++)
        {
            string type = Encoding.UTF8.GetString(Blob(ref fields));
            fields.Dword(); // reserved
            uint aliases = fields.Dword();
            var tags = new List<(string, string)>();
            for (uint a = 0; a < aliases; a++)
            {
                tags.Add((Encoding.UTF8.GetString(Blob(ref fields)), Encoding.UTF8.GetString(Blob(ref fields))));
            }
            items.Add(new(type, Blob(ref fields).ToArray()) { Tags = tags });
        }
        return items;
    }

    private static ReadOnlySpan<byte> Blob(ref Fields fields) => fields.Take(Wire.Size(fields.Dword(), MaxArchive, "Pasteboard field"));

    internal static byte[] Build(IReadOnlyList<PasteboardItem> items)
    {
        using var output = new MemoryStream();
        WriteItem(output, items);
        return output.ToArray();
    }

    private static void WriteItem(Stream output, IReadOnlyList<PasteboardItem> items)
    {
        byte[] word = new byte[4];
        void Put(uint value) { Wire.Put32(word, 0, value); output.Write(word); }
        void PutBlob(ReadOnlySpan<byte> data) { Put((uint)data.Length); output.Write(data); }
        Put((uint)items.Count);
        foreach (var item in items)
        {
            PutBlob(Encoding.UTF8.GetBytes(item.Type));
            Put(0);
            Put((uint)item.Tags.Count);
            foreach (var (name, value) in item.Tags)
            {
                PutBlob(Encoding.UTF8.GetBytes(name));
                PutBlob(Encoding.UTF8.GetBytes(value));
            }
            PutBlob(item.Data);
        }
    }

    /// <summary>Header is the 15 bytes after the message type.</summary>
    internal static bool Fits(byte[] header) => Wire.U32(header, 11) <= MaxCompressed && Wire.U32(header, 7) <= MaxArchive;

    internal static ClipboardMessage Decode(byte[] header, byte[] compressed)
    {
        int size = Wire.Size(Wire.U32(header, 7), MaxArchive, "Clipboard archive");
        byte[] archive = new byte[size];
        using (var inflater = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress))
            inflater.ReadExactly(archive);
        return new(header[1], Wire.U32(header, 3), Parse(archive));
    }

    internal static byte[] Message(IReadOnlyList<PasteboardItem> items) => Message(new ClipboardMessage(0, 0, [items]));

    internal static byte[] Message(ClipboardMessage board)
    {
        using var archive = new MemoryStream();
        foreach (var item in board.Items)
        {
            if (board.IsPromise && item.Any(flavor => flavor.Data.Length != 0))
                throw new ArgumentException("Clipboard declarations must contain only formats.", nameof(board));
            WriteItem(archive, item);
        }
        // One item with zero flavors is the empty data reply. A zero-length promise revokes ownership.
        if (board.Items.Count == 0 && !board.IsPromise) WriteItem(archive, []);
        if (archive.Length == 0 && board.IsPromise)
        {
            byte[] revoke = new byte[16];
            revoke[0] = 0x1f;
            revoke[2] = board.Flags;
            Wire.Put32(revoke, 4, board.RequestId);
            return revoke;
        }
        var message = PackedMessage(0x1f, board.RequestId, archive.GetBuffer().AsSpan(0, checked((int)archive.Length)));
        message[2] = board.Flags;
        return message;
    }

    internal static byte[] DropEvent(uint id, IReadOnlyList<DragItem> items)
    {
        ArgumentOutOfRangeException.ThrowIfZero(id);
        if (items.Count == 0) throw new ArgumentException("A drag requires at least one item.", nameof(items));
        using var archive = new MemoryStream();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            DragItem.ValidateName(item.Name);
            string url = FormattableString.Invariant($"file:///OrchardScreen/{i}/{Uri.EscapeDataString(item.Name)}") +
                (item.IsDirectory ? "/" : "");
            WriteItem(archive, [new("public.file-url", Encoding.UTF8.GetBytes(url)) { Tags = [("com.apple.ostype", "furl")] }]);
            if (archive.Length > 100 << 20) throw new ArgumentException("Drag archive exceeds 100 MiB.", nameof(items));
        }
        return PackedMessage(0x20, id, archive.GetBuffer().AsSpan(0, (int)archive.Length));
    }

    internal static byte[] CancelDrop(uint id)
    {
        ArgumentOutOfRangeException.ThrowIfZero(id);
        byte[] message = new byte[16];
        message[0] = 0x20;
        Wire.Put32(message, 4, id);
        return message;
    }

    private static byte[] PackedMessage(byte type, uint id, ReadOnlySpan<byte> archive)
    {
        using var output = new MemoryStream();
        output.Write(new byte[16]);
        using (var deflater = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflater.Write(archive);
        int limitMiB = type == 0x1f ? 32 : 7;
        if (output.Length - 16 > limitMiB << 20)
            throw new ArgumentException($"Compressed pasteboard exceeds {limitMiB} MiB.");
        byte[] message = output.ToArray();
        message[0] = type;
        Wire.Put32(message, 4, id);
        Wire.Put32(message, 8, (uint)archive.Length);
        Wire.Put32(message, 12, (uint)(message.Length - 16));
        return message;
    }
}
