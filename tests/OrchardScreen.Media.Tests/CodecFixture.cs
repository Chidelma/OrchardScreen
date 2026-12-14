namespace OrchardScreen.Media.Tests;

internal static class CodecFixture
{
    internal static void RequireFFmpeg()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Assert.Skip("The bundled FFmpeg targets Linux and Windows.");
        string codec = OperatingSystem.IsWindows() ? "avcodec-62.dll" : "libavcodec.so.62";
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, codec))) return;
        const string missing = "Fetch FFmpeg for the test host with scripts/fetch-ffmpeg.sh or scripts/fetch-ffmpeg.ps1.";
        if (Environment.GetEnvironmentVariable("ORCHARDSCREEN_REQUIRE_FFMPEG") == "1") Assert.Fail(missing);
        Assert.Skip(missing);
    }
}
