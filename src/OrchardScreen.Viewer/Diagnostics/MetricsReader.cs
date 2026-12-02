using System.Text.Json;

namespace OrchardScreen.Viewer.Diagnostics;

internal sealed record MetricsReadResult(IReadOnlyList<MetricsSummary> Sessions, int Skipped);

internal static class MetricsReader
{
    internal static string? LatestSummary(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var result = Read(directory);
        return result.Sessions.LastOrDefault() is { } latest ? MetricsFormatter.Format(latest) : null;
    }

    internal static MetricsReadResult Read(string path)
    {
        bool directory = Directory.Exists(path);
        var sessions = new Dictionary<Guid, MetricsSummary>();
        int skipped = 0;
        string[] files = directory ? Directory.GetFiles(path, "session-*.jsonl") : [path];
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            FileStream stream;
            try { stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) when (directory) { continue; }
            using var reader = new StreamReader(stream);
            MetricsSummary? current = null;
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var json = JsonDocument.Parse(line);
                    string? kind = json.RootElement.ValueKind == JsonValueKind.Object &&
                        json.RootElement.TryGetProperty("kind", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;
                    if (kind == "meta")
                    {
                        // Samples after an unsupported meta row belong to no session.
                        current = null;
                        if (json.RootElement.Deserialize(MetricsJson.Default.MetricsMeta) is not { Schema: 2 } meta)
                        {
                            skipped++;
                            continue;
                        }
                        if (!sessions.TryGetValue(meta.SessionId, out current))
                            sessions.Add(meta.SessionId, current = new(meta));
                        else current.Meta = meta;
                    }
                    // A segment's samples follow its meta row.
                    else if (kind == "sample" && current is not null)
                        current.Samples.Add(json.RootElement.Deserialize(MetricsJson.Default.MetricsSample)!);
                    else skipped++;
                }
                catch (JsonException) { skipped++; }
            }
        }
        return new(sessions.Values.OrderBy(s => s.Started).ToArray(), skipped);
    }
}
