using FFmpeg.AutoGen;

namespace OrchardScreen.Windows;

internal static class FFmpegLibrary
{
    private static readonly Lazy<uint> Version = new(() =>
    {
        ffmpeg.RootPath = AppContext.BaseDirectory;
        uint version = ffmpeg.avcodec_version();
        if (version >> 16 != 62)
            throw new NotSupportedException(
                $"Expected avcodec major 62, loaded {version >> 16}.{(version >> 8) & 255}.{version & 255}.");
        return version;
    });

    public static void Initialize() => _ = Version.Value;
}
