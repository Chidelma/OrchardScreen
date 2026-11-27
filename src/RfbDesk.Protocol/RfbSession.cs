using System.Net.Sockets;
using System.Security.Cryptography;

namespace RfbDesk.Protocol;

public sealed record ConnectionOptions(string Host, string User, int Port = 5900,
    int LogicalWidth = 1920, int LogicalHeight = 1080, bool Trace = false);

/// <summary>A single connection. Await ConnectAsync, then call ReadMessageAsync serially.
/// Events run inline on the reader. Dispose the session to close its socket.</summary>
public sealed partial class RfbSession(ConnectionOptions options) : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private readonly SessionInflater inflater = new();
    private readonly Dictionary<uint, CursorShape> cursors = [];
    private readonly Dictionary<string, long> counts = [];
    private Transport io = null!;
    private RecordLayer? records;
    private PixelFormat format;
    private bool started, ready, disposed;
    private int reading;

    public Framebuffer Framebuffer { get; private set; } = null!;
    public string DesktopName { get; private set; } = "";
    public string? KeyboardInputSource { get; private set; }
    public IReadOnlyDictionary<string, long> Counts => counts;
    public event Action<string>? Log;
    public event Action<FrameUpdate>? FrameUpdated;
    public event Action<DisplayLayout>? LayoutChanged;
    public event Action<CursorShape>? CursorChanged;

    public async Task ConnectAsync(Func<CancellationToken, ValueTask<string?>> password, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) throw new InvalidOperationException("Session already started.");
        started = true;
        try
        {
            if (options.LogicalWidth is < 1 or > 65535 || options.LogicalHeight is < 1 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(options), "Logical dimensions must be in 1..65535.");
            await client.ConnectAsync(options.Host, options.Port, ct);
            client.NoDelay = true;
            io = new(client.GetStream(), options.Trace ? Report : null);
            await Negotiate(ct);
            byte[] wrap = await Type33.Authenticate(io, options.User, password, Report, ct);
            records = new(wrap);
            CryptographicOperations.ZeroMemory(wrap);
            io.Records = records;
            await Initialize(ct);
            ready = true;
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private void Report(string text) => Log?.Invoke(text);
    private void Count(string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

    public async Task ReadMessageAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ready) throw new InvalidOperationException("ConnectAsync must complete first.");
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("A session read is already in progress.");
        try
        {
            await ReadServerMessage(ct);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            client.Dispose();
            records?.Dispose();
            inflater.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
