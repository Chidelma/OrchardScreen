using System.Globalization;
using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Clipboard;

internal sealed record ClipboardBitmap(byte[] Png, byte[] Dib);
internal sealed record WindowsContent(string? Text, ClipboardBitmap? Bitmap, bool Concealed)
{
    public bool IsEmpty => Text == null && Bitmap == null;
}

// One kind of content per sync: text when there is text, otherwise an image.
internal static class ClipboardFormats
{
    internal const int TextLimit = 4 << 20, PngLimit = 16 << 20;

    internal static string MacNewlines(string text) => text.Replace("\r\n", "\n");
    internal static string WindowsNewlines(string text) => MacNewlines(text).Replace("\n", "\r\n");

    internal static (IReadOnlyList<PasteboardItem> Items, string? Notice) ToMac(
        string? text, byte[]? png, long oversizedPngBytes = 0)
    {
        var items = new List<PasteboardItem>(1);
        string? notice = null;
        // Text wins: Excel and Word put a picture of the selection beside the text.
        if (text != null)
        {
            string normalized = MacNewlines(text);
            if (Fits(Encoding.UTF8.GetByteCount(normalized), TextLimit, "text", ref notice))
                items.Add(new(PasteboardTypes.Utf8Text, Encoding.UTF8.GetBytes(normalized)));
        }
        else if (Fits(png?.Length ?? oversizedPngBytes, PngLimit, "image", ref notice) && png is { Length: > 0 })
            items.Add(new(PasteboardTypes.Png, png));
        return (items, items.Count == 0 ? notice : null);
    }

    internal static async Task<(WindowsContent Content, string? Notice)> FromMacAsync(
        IReadOnlyList<PasteboardItem> items, Func<PasteboardItem, Task<ClipboardBitmap?>> decode)
    {
        byte[]? Data(string type) => items.FirstOrDefault(i => i.Type == type)?.Data;
        string? text = null, notice = null;
        if (Data(PasteboardTypes.Utf8Text) is { } utf8)
        {
            if (Fits(utf8.Length, TextLimit, "text", ref notice))
                text = WindowsNewlines(Encoding.UTF8.GetString(utf8));
        }
        else if (Data(PasteboardTypes.Utf16Text) is { } utf16)
        {
            string decoded = Encoding.BigEndianUnicode.GetString(utf16);
            if (Fits(Encoding.UTF8.GetByteCount(decoded), TextLimit, "text", ref notice))
                text = WindowsNewlines(decoded);
        }

        ClipboardBitmap? bitmap = null;
        var image = items.FirstOrDefault(i => i.Type == PasteboardTypes.Png)
            ?? items.FirstOrDefault(i => i.Type == PasteboardTypes.Tiff);
        bool hasText = Data(PasteboardTypes.Utf8Text) != null || Data(PasteboardTypes.Utf16Text) != null;
        if (!hasText && image is { Data.Length: > 0 } &&
            (image.Type != PasteboardTypes.Png || Fits(image.Data.Length, PngLimit, "image", ref notice)))
        {
            bitmap = await decode(image);
            if (bitmap != null && !Fits(bitmap.Png.Length, PngLimit, "image", ref notice))
                bitmap = null;
        }

        var content = new WindowsContent(text, bitmap, Data(PasteboardTypes.Concealed) != null);
        return (content, content.IsEmpty ? notice : null);
    }

    private static bool Fits(long size, int limit, string kind, ref string? notice)
    {
        if (size <= limit) return true;
        const double mb = 1 << 20;
        // Round up, so an amount over the limit never reads as equal to it.
        double amount = Math.Ceiling(size / mb * 10) / 10;
        notice ??= $"Clipboard not synced: {kind} is {amount.ToString("0.#", CultureInfo.InvariantCulture)} MB " +
            $"(limit {limit / (1 << 20)} MB).";
        return false;
    }

    /// <summary>Every item of <paramref name="part"/> appears in <paramref name="whole"/> with the same bytes.</summary>
    internal static bool Contains(IReadOnlyList<PasteboardItem> whole, IReadOnlyList<PasteboardItem> part) =>
        part.All(p => whole.Any(w => w.Type == p.Type && w.Data.AsSpan().SequenceEqual(p.Data)));

    internal static bool Same(IReadOnlyList<PasteboardItem> left, IReadOnlyList<PasteboardItem> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (left[i].Type != right[i].Type || !left[i].Data.AsSpan().SequenceEqual(right[i].Data))
                return false;
        return true;
    }
}
