using System.Diagnostics;
using System.IO;
using System.Text;

namespace OrchardScreen.Viewer.Diagnostics;

internal sealed class PerfLog : IDisposable
{
#if DEBUG
    private const string Build = "Debug";
#else
    private const string Build = "Release";
#endif
    // Several viewer windows can be connected. Only the newest connection owns perf.log.
    private static readonly Lock fileGate = new();
    private static PerfLog? owner;
    private readonly PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
    private readonly long started = Stopwatch.GetTimestamp();
    private PerfGc baseline = PerfGc.Read();
    private readonly string sessionInfo;
    private readonly Action<string> reportError;
    private FileStream? file;
    private string? publishedAdapter;
    public volatile string? Adapter;
    public PerfCounters Counters { get; } = new();

    public PerfLog(string path, int width, int height, int hz, Action<string> reportError)
    {
        this.reportError = reportError;
        sessionInfo = $"build={Build} framebuffer={width}x{height} refresh={(hz > 1 ? $"{hz}Hz" : "unknown")}";
        lock (fileGate)
        {
            owner?.CloseFile();
            owner = this;
            WriteFile(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                file = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                WriteHeader();
                WriteLine(new PerfInterval().Format(0, default, header: true));
                file.Flush();
            });
        }
        _ = Run();
    }

    private async Task Run()
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            var interval = Counters.Take();
            var gc = PerfGc.Read();
            double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            lock (fileGate)
            {
                if (file is not null)
                    WriteFile(() =>
                    {
                        if (Adapter != publishedAdapter) WriteHeader();
                        WriteLine(interval.Format(elapsed, gc - baseline));
                        file.Flush();
                    });
            }
            baseline = gc;
        }
    }

    // DXGI creates the real device lazily. Reserve a fixed byte count so its name can be filled
    // in after an idle/minimized first second, without moving or losing any interval rows.
    private void WriteHeader()
    {
        publishedAdapter = Adapter;
        string name = publishedAdapter ?? "unavailable";
        var line = $"{sessionInfo} adapter=\"{name}\"";
        const int headerBytes = 640; // DXGI_ADAPTER_DESC.Description holds at most 128 UTF-16 code units.
        file!.Position = 0;
        WriteLine(line + new string(' ', headerBytes - Encoding.UTF8.GetByteCount(line)));
        file.Seek(0, SeekOrigin.End);
    }

    private void WriteLine(string line) => file!.Write(Encoding.UTF8.GetBytes(line + "\n"));

    // A diagnostic file failure must leave input, rendering and disconnect usable.
    private void WriteFile(Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CloseFile();
            reportError(ex.Message);
        }
    }

    private void CloseFile()
    {
        var stream = file;
        file = null;
        try { stream?.Dispose(); }
        catch (IOException ex) { reportError(ex.Message); }
    }

    public void Dispose()
    {
        timer.Dispose();
        lock (fileGate)
        {
            if (file is not null && Adapter != publishedAdapter) WriteFile(WriteHeader);
            CloseFile();
            if (owner == this) owner = null;
        }
    }
}
