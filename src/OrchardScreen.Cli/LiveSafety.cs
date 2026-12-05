using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace OrchardScreen.Cli;

internal static class LiveSafety
{
    internal static void RequireLocalMac(string host)
    {
        if (!OperatingSystem.IsMacOS() || !IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address))
            throw new IOException("Live input requires a macOS loopback IP to verify the target's HIDIdleTime.");
    }

    internal static Process StartSanitizedProcess(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        info.Environment.Remove("ORCHARDSCREEN_PASSWORD");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try { return Process.Start(info) ?? throw new IOException($"Could not start {executable}."); }
        catch (Win32Exception e) { throw new IOException($"Could not start {executable}.", e); }
    }

    internal static double ParseIdleSeconds(string output)
    {
        ulong? minimum = null;
        foreach (Match field in Regex.Matches(output, @"""HIDIdleTime""\s*=\s*([^\s,}]*)"))
        {
            if (!ulong.TryParse(field.Groups[1].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
                throw new IOException("Invalid HIDIdleTime.");
            minimum = minimum.HasValue ? Math.Min(minimum.Value, value) : value;
        }
        return (minimum ?? throw new IOException("Missing HIDIdleTime.")) / 1e9;
    }

    private static async Task<double> ReadIdleSeconds(CancellationToken ct)
    {
        using var ioreg = StartSanitizedProcess("/usr/sbin/ioreg", "-r", "-c", "IOHIDSystem", "-d", "1");
        string output = await ioreg.StandardOutput.ReadToEndAsync(ct);
        await ioreg.WaitForExitAsync(ct);
        if (ioreg.ExitCode != 0) throw new IOException("Cannot determine HIDIdleTime.");
        return ParseIdleSeconds(output);
    }

    internal static double RequireIdle(double seconds) => double.IsFinite(seconds) && seconds > 60
        ? seconds : throw new IOException($"HIDIdleTime must exceed 60s (observed {seconds:F3}s).");

    internal static async Task<double> RequireMacIdleAsync(CancellationToken ct, Func<CancellationToken, Task<double>>? read = null)
    {
        double seconds = await (read ?? ReadIdleSeconds)(ct);
        ct.ThrowIfCancellationRequested();
        return RequireIdle(seconds);
    }
}
