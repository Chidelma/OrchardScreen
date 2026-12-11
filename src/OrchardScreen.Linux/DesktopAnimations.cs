using System.ComponentModel;
using System.Diagnostics;

namespace OrchardScreen.Linux;

/// <summary>Whether the desktop wants animations: GNOME's <c>enable-animations</c> setting, read once in the
/// background. Other desktops, a missing <c>gsettings</c>, or a read that hasn't finished count as yes.</summary>
internal static class DesktopAnimations
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly Task<bool> reading = Task.Run(ReadAsync);

    public static bool Enabled => !reading.IsCompletedSuccessfully || reading.Result;

    internal static bool Parse(string? output) => output?.Trim() != "false";

    private static async Task<bool> ReadAsync()
    {
        var start = new ProcessStartInfo("gsettings")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "get", "org.gnome.desktop.interface", "enable-animations" }) start.ArgumentList.Add(argument);
        using var limit = new CancellationTokenSource(Timeout);
        Process process;
        try { process = Process.Start(start)!; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return true; }
        using (process)
        {
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                _ = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return process.ExitCode != 0 || Parse(await output);
            }
            catch (OperationCanceledException)
            {
                // A hung gsettings would otherwise outlive the app's interest in it.
                try { process.Kill(); } catch (InvalidOperationException) { }
                return true;
            }
        }
    }
}
