using System.Net.Sockets;
using System.Security.Cryptography;

namespace RfbDesk.Protocol;

[Flags]
public enum PointerButtons : byte
{
    None = 0, Left = 1, Middle = 2, Right = 4,
    ScrollUp = 8, ScrollDown = 16, ScrollLeft = 32, ScrollRight = 64
}

public sealed record ConnectionOptions(string Host, string User, int Port = 5900,
    int LogicalWidth = 1920, int LogicalHeight = 1080, bool Trace = false);

/// <summary>A single connection. Await ConnectAsync, then call ReadMessageAsync serially.
/// Frame, layout and cursor callbacks run on the reader. Trace callbacks also run on senders.
/// Input can be sent from other threads after ConnectAsync completes.</summary>
public sealed partial class RfbSession(ConnectionOptions options) : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private readonly SessionInflater inflater = new();
    private readonly Dictionary<uint, CursorShape> cursors = [];
    private readonly Dictionary<string, long> counts = [];
    private Transport io = null!;
    private PixelFormat format;
    private bool started;
    private volatile bool ready, disposed;
    private int reading;

    private volatile Framebuffer framebuffer = null!;
    public Framebuffer Framebuffer => framebuffer;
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
            var transport = new Transport(client.GetStream(), options.Trace ? Report : null);
            await Negotiate(transport, ct);
            byte[] wrap = await Type33.Authenticate(transport, options.User, password, Report, ct);
            var recordLayer = new RecordLayer(wrap);
            CryptographicOperations.ZeroMemory(wrap);
            await Initialize(transport, recordLayer, ct);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private void Report(string text) => Log?.Invoke(text);
    private void Count(string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

    /// <summary>Send an X11 keysym transition. Input may be sent concurrently with the reader.</summary>
    public ValueTask SendKeyAsync(uint keysym, bool down, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("KeyEvent", Messages.KeyEvent(keysym, down), ct);
    }

    /// <summary>Send framebuffer pixel coordinates and the complete RFB button mask.
    /// A wheel step uses a scroll bit followed by its release.</summary>
    public ValueTask SendPointerAsync(int x, int y, PointerButtons buttons, CancellationToken ct = default)
    {
        EnsureReady();
        var frame = Framebuffer;
        if ((uint)x >= frame.Width) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= frame.Height) throw new ArgumentOutOfRangeException(nameof(y));
        return io.Send("PointerEvent", Messages.PointerEvent(x, y, buttons), ct);
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ready) throw new InvalidOperationException("ConnectAsync must complete first.");
    }

    public async Task ReadMessageAsync(CancellationToken ct = default)
    {
        EnsureReady();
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
            io?.Dispose();
            inflater.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
