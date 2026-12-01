using System.Buffers.Binary;
using System.Text;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Viewer.Tests;

public class ClipboardFormatTests
{
    [Theory]
    [InlineData("", "", "")]
    [InlineData("a\rb", "a\rb", "a\rb")]
    [InlineData("a\r\nb\nc", "a\nb\nc", "a\r\nb\r\nc")]
    [InlineData("\n\n", "\n\n", "\r\n\r\n")]
    [InlineData("\r\r\n", "\r\n", "\r\r\n")]
    public void LineEndings(string input, string mac, string windows)
    {
        Assert.Equal(mac, ClipboardFormats.MacNewlines(input));
        Assert.Equal(windows, ClipboardFormats.WindowsNewlines(input));
    }

    [Fact]
    public async Task TextWinsOverImagesAndRecognizesEmptyPrivacyMarker()
    {
        var (content, notice) = await ClipboardFormats.FromMacAsync([
            new(PasteboardTypes.Tiff, [4]), new(PasteboardTypes.Utf16Text, [0, 65]),
            new(PasteboardTypes.Concealed, []), new(PasteboardTypes.Png, [1, 2, 3]),
            new(PasteboardTypes.Utf8Text, "猫\n🐈"u8.ToArray())], _ => throw new InvalidOperationException());
        Assert.Equal("猫\r\n🐈", content.Text);
        Assert.Null(content.Bitmap);
        Assert.True(content.Concealed);
        Assert.Null(notice);
        Assert.Equal([PasteboardTypes.Utf8Text], ClipboardFormats.ToMac("cells", [1]).Items.Select(i => i.Type));
    }

    [Fact]
    public async Task WithoutTextPrefersPngOverTiff()
    {
        byte[] png = [1, 2, 3];
        var (content, _) = await ClipboardFormats.FromMacAsync([new(PasteboardTypes.Tiff, [4]), new(PasteboardTypes.Png, png)],
            item =>
            {
                Assert.Equal(PasteboardTypes.Png, item.Type);
                return Task.FromResult<ClipboardBitmap?>(new(item.Data, [5]));
            });
        Assert.Null(content.Text);
        Assert.Same(png, content.Bitmap?.Png);
    }

    [Fact]
    public async Task FallsBackToBigEndianTextAndConvertsTiff()
    {
        var (text, _) = await ClipboardFormats.FromMacAsync([
            new(PasteboardTypes.Utf16Text, Encoding.BigEndianUnicode.GetBytes("猫🐈\n"))], _ => throw new InvalidOperationException());
        Assert.Equal("猫🐈\r\n", text.Text);
        var (content, notice) = await ClipboardFormats.FromMacAsync([new(PasteboardTypes.Tiff, [1, 2])], item =>
            {
                Assert.Equal(PasteboardTypes.Tiff, item.Type);
                return Task.FromResult<ClipboardBitmap?>(new([3], [4]));
            });
        Assert.Equal(new byte[] { 3 }, content.Bitmap?.Png);
        Assert.False(content.Concealed);
        Assert.Null(notice);
    }

    [Fact]
    public async Task EmptyUnknownAndUndecodableItemsLeaveClipboardAlone()
    {
        IReadOnlyList<PasteboardItem>[] examples =
            [[], [new(PasteboardTypes.Html, [1]), new(PasteboardTypes.Concealed, [])], [new(PasteboardTypes.Tiff, [2])]];
        foreach (var items in examples)
        {
            var (content, notice) = await ClipboardFormats.FromMacAsync(items, _ => Task.FromResult<ClipboardBitmap?>(null));
            Assert.True(content.IsEmpty);
            Assert.Null(notice);
        }
    }

    [Fact]
    public async Task TextLimitIncludesExactBoundaryAndMeasuresFallbackInUtf8Bytes()
    {
        const int limit = ClipboardFormats.TextLimit;
        string boundary = new('a', limit);
        Assert.Single(ClipboardFormats.ToMac(boundary, null).Items);
        var over = ClipboardFormats.ToMac(boundary + "é", null);
        Assert.Empty(over.Items);
        Assert.Equal("Clipboard not synced: text is 4.1 MB (limit 4 MB).", over.Notice);

        string tooLarge = new('猫', limit / 3 + 1);
        var item = new PasteboardItem(PasteboardTypes.Utf16Text, Encoding.BigEndianUnicode.GetBytes(tooLarge));
        var (content, notice) = await ClipboardFormats.FromMacAsync([item], _ => throw new InvalidOperationException());
        Assert.True(content.IsEmpty);
        Assert.NotNull(notice);
    }

    [Fact]
    public async Task ImageLimitAppliesToEncodedPngAndOnlyReportsIfNothingElseTransfers()
    {
        byte[] big = new byte[24 << 20];
        var text = new PasteboardItem(PasteboardTypes.Utf8Text, "hi"u8.ToArray());
        var png = new PasteboardItem(PasteboardTypes.Png, big);
        var (mixed, quiet) = await ClipboardFormats.FromMacAsync([text, png], _ => throw new InvalidOperationException());
        Assert.Equal("hi", mixed.Text);
        Assert.Null(mixed.Bitmap);
        Assert.Null(quiet);
        var (empty, notice) = await ClipboardFormats.FromMacAsync([new(PasteboardTypes.Tiff, [1])],
            _ => Task.FromResult<ClipboardBitmap?>(new(big, [])));
        Assert.True(empty.IsEmpty);
        Assert.Equal("Clipboard not synced: image is 24 MB (limit 16 MB).", notice);

        var partial = ClipboardFormats.ToMac("hi", big);
        Assert.Equal(PasteboardTypes.Utf8Text, Assert.Single(partial.Items).Type);
        Assert.Null(partial.Notice);
        Assert.Equal(notice, ClipboardFormats.ToMac(null, big).Notice);
        // A native PNG can exceed the CLR array limit. Its length alone suffices.
        Assert.Equal("Clipboard not synced: image is 3072 MB (limit 16 MB).",
            ClipboardFormats.ToMac(null, null, 3L << 30).Notice);
        Assert.Null(ClipboardFormats.ToMac("hi", null, 3L << 30).Notice);
        Assert.Single(ClipboardFormats.ToMac(null, new byte[ClipboardFormats.PngLimit]).Items);
        // Oversized text is reported, never replaced by the picture beside it.
        var oversized = ClipboardFormats.ToMac(new string('a', ClipboardFormats.TextLimit + 1), [1]);
        Assert.Empty(oversized.Items);
        Assert.Equal("Clipboard not synced: text is 4.1 MB (limit 4 MB).", oversized.Notice);
        var (fromMac, macNotice) = await ClipboardFormats.FromMacAsync([
            new(PasteboardTypes.Utf8Text, new byte[ClipboardFormats.TextLimit + 1]), new(PasteboardTypes.Png, [1])],
            _ => throw new InvalidOperationException());
        Assert.True(fromMac.IsEmpty);
        Assert.Equal(oversized.Notice, macNotice);
    }

    [Fact]
    public void BaselineComparesOrderedTypesAndEveryByte()
    {
        PasteboardItem[] items = [new("a", [1, 2]), new("b", [3])];
        Assert.True(ClipboardFormats.Same(items, [new("a", [1, 2]), new("b", [3])]));
        Assert.False(ClipboardFormats.Same(items, [items[1], items[0]]));
        Assert.False(ClipboardFormats.Same(items, [new("c", [1, 2]), items[1]]));
        Assert.False(ClipboardFormats.Same(items, [items[0], new("b", [4])]));
        Assert.False(ClipboardFormats.Same(items, [items[0]]));
    }

    [Fact]
    public void DibV5DescribesTopDownStraightAlphaAndBecomesDecodableBmp()
    {
        byte[] pixels = [10, 20, 30, 128, 4, 5, 6, 255];
        var dib = PackedDib.FromBgra(1, 2, pixels);
        var bmp = Assert.IsType<byte[]>(PackedDib.AsBmp(dib));
        Assert.Equal("BM"u8.ToArray(), bmp[..2]);
        Assert.Equal(138, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10)));
        Assert.Equal(-2, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8)));
        Assert.Equal(0xff000000u, BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(52)));
        Assert.Equal(pixels, bmp[138..]);
    }

    [Theory]
    [InlineData(12, 1, 0, 0, 18)]
    [InlineData(40, 8, 0, 0, 1064)]
    [InlineData(40, 16, 3, 0, 52)]
    [InlineData(40, 8, 0, 7, 68)]
    public void DibPixelOffsetIncludesPaletteAndExternalMasks(int header, int depth, int compression, int colors, int offset)
    {
        byte[] dib = new byte[offset + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, header);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(header == 12 ? 10 : 14), (ushort)depth);
        if (header >= 40)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16), compression);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(32), colors);
        }
        var bmp = Assert.IsType<byte[]>(PackedDib.AsBmp(dib));
        Assert.Equal(14 + offset, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10)));
        Assert.Null(PackedDib.AsBmp(dib[..offset]));
    }
}
