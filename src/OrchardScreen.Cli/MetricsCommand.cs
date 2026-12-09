using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Cli;

internal static class MetricsCommand
{
    internal static void Run(string? path, string? prefix, int last, bool timeline, TextWriter output)
    {
        path ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrchardScreen", "metrics");
        MetricsFormatter.WriteReport(path, output, prefix, last, timeline);
    }
}
