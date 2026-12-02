using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Cli;

internal static class MetricsCommand
{
    internal const string Usage = "orchardscreen-cli metrics [path] [--session <id-prefix>] [--last N] [--timeline]";

    internal static void Run(string[] args, TextWriter output)
    {
        string? path = null, prefix = null;
        int last = int.MaxValue;
        bool timeline = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--timeline": timeline = true; break;
                case "--session":
                    if (++i >= args.Length) throw new ArgumentException(Usage);
                    prefix = args[i].Replace("-", "");
                    if (prefix.Length is 0 or > 32 || !prefix.All(Uri.IsHexDigit)) throw new ArgumentException(Usage);
                    break;
                case "--last":
                    if (++i >= args.Length || !int.TryParse(args[i], out last) || last <= 0)
                        throw new ArgumentException(Usage);
                    break;
                default:
                    if (path is not null || args[i].StartsWith('-')) throw new ArgumentException(Usage);
                    path = args[i];
                    break;
            }
        }
        path ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrchardScreen", "metrics");
        MetricsFormatter.WriteReport(path, output, prefix, last, timeline);
    }
}
