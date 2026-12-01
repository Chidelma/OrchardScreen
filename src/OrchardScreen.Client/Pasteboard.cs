using System.IO.Compression;

namespace OrchardScreen.Client;

/// <summary>One pasteboard flavor: a uniform type identifier and its bytes.</summary>
public sealed record PasteboardItem(string Type, byte[] Data);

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

    internal static IReadOnlyList<PasteboardItem> Parse(ReadOnlySpan<byte> archive)
    {
        if (archive.IsEmpty) return [];
        var fields = new Fields(archive);
        uint count = fields.Dword();
        var items = new List<PasteboardItem>();
        for (uint i = 0; i < count; i++)
        {
            string type = System.Text.Encoding.UTF8.GetString(Blob(ref fields));
            fields.Dword(); // reserved
            uint aliases = fields.Dword();
            for (uint a = 0; a < aliases; a++)
            {
                Blob(ref fields);
                Blob(ref fields);
            }
            items.Add(new(type, Blob(ref fields).ToArray()));
        }
        fields.End();
        return items;
    }

    private static ReadOnlySpan<byte> Blob(ref Fields fields) => fields.Take(Wire.Size(fields.Dword(), MaxArchive, "Pasteboard field"));

    internal static byte[] Build(IReadOnlyList<PasteboardItem> items)
    {
        using var output = new MemoryStream();
        byte[] word = new byte[4];
        void Put(uint value) { Wire.Put32(word, 0, value); output.Write(word); }
        void PutBlob(ReadOnlySpan<byte> data) { Put((uint)data.Length); output.Write(data); }
        Put((uint)items.Count);
        foreach (var item in items)
        {
            PutBlob(System.Text.Encoding.UTF8.GetBytes(item.Type));
            Put(0);
            Put(0);
            PutBlob(item.Data);
        }
        return output.ToArray();
    }

    /// <summary>Header is the 15 bytes after the message type.</summary>
    internal static bool Fits(byte[] header) => Wire.U32(header, 11) <= MaxCompressed && Wire.U32(header, 7) <= MaxArchive;

    internal static IReadOnlyList<PasteboardItem> Decode(byte[] header, byte[] compressed)
    {
        int size = Wire.Size(Wire.U32(header, 7), MaxArchive, "Clipboard archive");
        byte[] archive = new byte[size];
        using (var inflater = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress))
            inflater.ReadExactly(archive);
        return Parse(archive);
    }

    internal static byte[] Message(IReadOnlyList<PasteboardItem> items)
    {
        byte[] archive = Build(items);
        using var output = new MemoryStream();
        output.Write(new byte[16]);
        using (var deflater = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflater.Write(archive);
        byte[] message = output.ToArray();
        message[0] = 0x1f;
        Wire.Put32(message, 8, (uint)archive.Length);
        Wire.Put32(message, 12, (uint)(message.Length - 16));
        return message;
    }
}
