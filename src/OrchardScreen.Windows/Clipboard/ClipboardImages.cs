using System.IO;
using System.Runtime.InteropServices;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Clipboard;
using Windows.Graphics.Imaging;

namespace OrchardScreen.Windows.Clipboard;

internal static class ClipboardImages
{
    private sealed record Pixels(uint Width, uint Height, byte[] Bgra);

    public static async Task<ClipboardBitmap?> FromMacAsync(PasteboardItem image)
    {
        try
        {
            bool png = image.Type == PasteboardTypes.Png;
            var pixels = await Decode(image.Data, png ? BitmapDecoder.PngDecoderId : BitmapDecoder.TiffDecoderId).ConfigureAwait(false);
            if (pixels == null) return null;
            byte[] encoded = png ? image.Data : await EncodePng(pixels).ConfigureAwait(false);
            // Only the encoded PNG counts toward the limit. No DIB is needed for a rejected item.
            byte[] dib = encoded.Length > ClipboardFormats.PngLimit ? [] :
                PackedDib.FromBgra((int)pixels.Width, (int)pixels.Height, pixels.Bgra);
            return new(encoded, dib);
        }
        catch (Exception ex) when (BadImage(ex)) { return null; }
    }

    public static async Task<byte[]?> DibToPngAsync(byte[] dib)
    {
        try
        {
            var bmp = PackedDib.AsBmp(dib);
            if (bmp == null) return null;
            var pixels = await Decode(bmp, BitmapDecoder.BmpDecoderId).ConfigureAwait(false);
            return pixels == null ? null : await EncodePng(pixels).ConfigureAwait(false);
        }
        catch (Exception ex) when (BadImage(ex)) { return null; }
    }

    private static bool BadImage(Exception ex) =>
        ex is COMException or ArgumentException or IOException or NotSupportedException or OverflowException;

    private static async Task<Pixels?> Decode(byte[] data, Guid codec)
    {
        using var memory = new MemoryStream(data, writable: false);
        using var stream = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask().ConfigureAwait(false);
        if ((ulong)decoder.PixelWidth * decoder.PixelHeight > (ulong)(Array.MaxLength - 124) / 4)
            return null;
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
        return new(decoder.PixelWidth, decoder.PixelHeight, pixels.DetachPixelData());
    }

    private static async Task<byte[]> EncodePng(Pixels pixels)
    {
        using var memory = new MemoryStream();
        using var stream = memory.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask().ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            pixels.Width, pixels.Height, 96, 96, pixels.Bgra);
        await encoder.FlushAsync().AsTask().ConfigureAwait(false);
        return memory.ToArray();
    }
}
