using System.Security.Cryptography;
using System.Text;

namespace OrchardScreen.Viewer.Hosts;

/// <summary>A small picture of each saved Mac's screen from its last session, for the launcher's cards: one PNG per
/// login in the pictures folder next to settings.json. Turning the setting off deletes them all.</summary>
public static class ScreenPictures
{
    /// <summary>The largest picture kept: twice a gallery card, so it stays sharp at 200% scale.</summary>
    public const int MaxWidth = 640, MaxHeight = 400;

    internal static string Folder { get; set; } = Path.Combine(SettingsStore.Folder, "pictures");

    // Hashed so a file name never shows the user name or address.
    internal static string PathFor(SavedHost host) => Path.Combine(Folder,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(host.Key.ToLowerInvariant())))[..32] + ".png");

    public static string? Find(SavedHost host)
    {
        string path = PathFor(host);
        return File.Exists(path) ? path : null;
    }

    public static void Save(SavedHost host, byte[] png)
    {
        Directory.CreateDirectory(Folder);
        string path = PathFor(host), temporary = path + ".tmp";
        File.WriteAllBytes(temporary, png);
        File.Move(temporary, path, overwrite: true);
    }

    public static void Delete(SavedHost host) => File.Delete(PathFor(host));

    public static void DeleteAll()
    {
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    /// <summary>Shrinks 32-bit pixels to fit <see cref="MaxWidth"/> × <see cref="MaxHeight"/> by averaging each
    /// output pixel's source area. Returns tightly packed rows; a picture that already fits is only repacked.</summary>
    public static (int Width, int Height, byte[] Pixels) Shrink(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        double scale = Math.Min(1, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
        int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
        var output = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int top = y * height / h, bottom = Math.Max(top + 1, (y + 1) * height / h);
            for (int x = 0; x < w; x++)
            {
                int left = x * width / w, right = Math.Max(left + 1, (x + 1) * width / w);
                int b = 0, g = 0, r = 0, count = (bottom - top) * (right - left);
                for (int sy = top; sy < bottom; sy++)
                {
                    var row = pixels.Slice(sy * stride + left * 4, (right - left) * 4);
                    for (int i = 0; i < row.Length; i += 4) { b += row[i]; g += row[i + 1]; r += row[i + 2]; }
                }
                int o = (y * w + x) * 4;
                (output[o], output[o + 1], output[o + 2], output[o + 3]) = ((byte)(b / count), (byte)(g / count), (byte)(r / count), 255);
            }
        }
        return (w, h, output);
    }
}
