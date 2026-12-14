using System.Security.Cryptography;
using System.Text;

namespace OrchardScreen.Desktop.Hosts;

/// <summary>Each saved Mac's screen from its last session, for the launcher's cards. Turning the setting off deletes
/// them all.</summary>
public static class ScreenPictures
{
    /// <summary>Twice a gallery card, so it stays sharp at 200% scale.</summary>
    public const int MaxWidth = 640, MaxHeight = 400;

    internal static string Folder { get; set; } = Path.Combine(SettingsStore.Folder, "pictures");

    // Hashed so a file name never shows the user name or address.
    internal static string PathFor(SavedHost host) => Path.Combine(Folder,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(host.Key)))[..32] + ".png");

    public static string? Find(SavedHost host)
    {
        string path = PathFor(host);
        return File.Exists(path) ? path : null;
    }

    private static readonly Lock gate = new();
    private static readonly HashSet<Writer> writers = [];
    // guarded by gate. Kept here, so captures never read the settings file while the UI writes it.
    private static bool enabled = true;
    private static bool enabledLoaded;

    internal static Writer? Start(SavedHost host)
    {
        lock (gate)
        {
            if (!enabledLoaded) enabled = SettingsStore.Load().SaveScreenPictures;
            enabledLoaded = true;
        }
        return Start(host, HostStore.Load());
    }

    // None for a login the launcher no longer has, e.g. forgotten while its viewer reconnected.
    internal static Writer? Start(SavedHost host, IEnumerable<SavedHost> saved) =>
        saved.Any(h => h.Key == host.Key) ? new(host) : null;

    /// <summary>Turning it off deletes every picture; sessions keep their writers, so turning it on again resumes them.</summary>
    public static void SetEnabled(bool on)
    {
        lock (gate)
        {
            enabled = on;
            enabledLoaded = true;
            if (on) return;
            try { Directory.Delete(Folder, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }
    }

    /// <summary>One viewer session. A capture can outlive the session, or the login on the launcher.</summary>
    internal sealed class Writer : IDisposable
    {
        internal string Key { get; }
        private readonly string path;

        internal Writer(SavedHost host)
        {
            Key = host.Key;
            path = PathFor(host);
            lock (gate) writers.Add(this);
        }

        public bool IsActive { get { lock (gate) return writers.Contains(this); } }
        public bool CanCapture() { lock (gate) return enabled && writers.Contains(this); }

        public void Save(byte[] png)
        {
            // Delete, turning the setting off or the session's end may have run while the picture was encoding.
            lock (gate)
            {
                if (!enabled || !writers.Contains(this)) return;
                Write(path, png);
            }
        }

        public void Dispose()
        {
            lock (gate) writers.Remove(this);
        }
    }

    private static void Write(string path, byte[] png)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Folder);
        else
        {
            const UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Directory.CreateDirectory(Folder, file | UnixFileMode.UserExecute);
            options.UnixCreateMode = file;
        }
        string temporary = path + ".tmp";
        // Never reuse a leftover file with unknown permissions.
        File.Delete(temporary);
        try
        {
            using (var stream = new FileStream(temporary, options)) stream.Write(png);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static void Delete(SavedHost host)
    {
        lock (gate)
        {
            string key = host.Key, path = PathFor(host);
            writers.RemoveWhere(writer => writer.Key == key);
            try
            {
                try { File.Delete(path); }
                finally { File.Delete(path + ".tmp"); }
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static (int Width, int Height) Fit(int width, int height)
    {
        double scale = Math.Min(1, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>Returns tightly packed rows; a picture that already fits is only repacked.</summary>
    public static (int Width, int Height, byte[] Pixels) Shrink(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        var (w, h) = Fit(width, height);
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
