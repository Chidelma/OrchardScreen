using System.Globalization;
using System.IO;
using System.Text.Json;

namespace OrchardScreen.Viewer.Diagnostics;

/// <summary>JSON Lines segments for one viewer. Rotation leaves space for the next segment and
/// skips files open in other viewers. A reader may follow the active segment with FileShare.ReadWrite.</summary>
internal sealed class MetricsSegmentWriter(string directory, MetricsMeta meta, long segmentBytes = 4L << 20, long budgetBytes = 64L << 20) : IDisposable
{
    private FileStream? stream;
    private int sequence;
    private bool hasSample;

    public void WriteMeta(MetricsMeta next)
    {
        meta = next;
        var row = JsonSerializer.SerializeToUtf8Bytes(meta, MetricsJson.Default.MetricsMeta);
        if (NeedsSegment(row.Length)) Open();
        else WriteLine(row);
    }

    public void Write(MetricsSample sample)
    {
        var row = JsonSerializer.SerializeToUtf8Bytes(sample, MetricsJson.Default.MetricsSample);
        if (NeedsSegment(row.Length)) Open();
        WriteLine(row);
        hasSample = true;
    }

    private bool NeedsSegment(int length) =>
        stream is null || hasSample && stream.Position + length + 1 > segmentBytes;

    private void Open()
    {
        stream?.Dispose();
        Directory.CreateDirectory(directory);
        MakeRoom();
        hasSample = false;
        // Every segment carries the session's start time, so names sort by sequence even if the clock moves back.
        var stamp = meta.Utc.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"session-{stamp}-{meta.SessionId:N}-{sequence++:D4}.jsonl");
        stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        WriteLine(JsonSerializer.SerializeToUtf8Bytes(meta, MetricsJson.Default.MetricsMeta));
    }

    private void WriteLine(ReadOnlySpan<byte> row)
    {
        stream!.Write(row);
        stream.WriteByte((byte)'\n');
        stream.Flush();
    }

    private void MakeRoom()
    {
        var segments = new DirectoryInfo(directory).GetFiles("session-*.jsonl");
        long total = segments.Sum(file => file.Length);
        foreach (var file in segments.OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= budgetBytes - segmentBytes) break;
            long length = file.Length;
            try
            {
                // Unix allows unlinking an open segment. Hold the exclusive share lock through deletion.
                using var exclusive = OperatingSystem.IsWindows() ? null : file.Open(FileMode.Open, FileAccess.Read, FileShare.None);
                file.Delete();
                total -= length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => stream?.Dispose();
}
