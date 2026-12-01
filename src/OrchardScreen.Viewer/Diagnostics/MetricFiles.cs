using System.Globalization;
using System.IO;

namespace OrchardScreen.Viewer.Diagnostics;

/// <summary>JSON Lines segments for one viewer. Rotation leaves space for the next segment and
/// skips files open in other viewers. A reader may follow the active segment with FileShare.ReadWrite.</summary>
internal sealed class MetricFiles(string directory, long segmentBytes = 4L << 20, long budgetBytes = 64L << 20) : IDisposable
{
    public Guid SessionId { get; } = Guid.NewGuid();
    private FileStream? stream;
    private int sequence;

    public void Write(ReadOnlySpan<byte> row)
    {
        if (stream is null || stream.Position + row.Length + 1 > segmentBytes)
        {
            stream?.Dispose();
            Directory.CreateDirectory(directory);
            MakeRoom();
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            var path = Path.Combine(directory, $"session-{stamp}-{SessionId:N}-{sequence++:D4}.jsonl");
            stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        stream.Write(row);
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
                file.Delete();
                total -= length;
            }
            catch (IOException) { } // Windows keeps a segment while a viewer has it open.
        }
    }

    public void Dispose() => stream?.Dispose();
}
