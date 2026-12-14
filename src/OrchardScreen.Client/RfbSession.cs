using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace OrchardScreen.Client;

/// <summary>One FramebufferUpdate. Latency runs from the moment the request it answers was written to the
/// arrival of the record holding the update's first byte. Busy runs from that arrival until every rectangle is
/// read and decoded; Decode is the part of Busy spent inflating, painting and copying. Bytes count the decrypted message. Pixels are painted from encoded data;
/// Copied are moved by CopyRect.</summary>
public readonly record struct UpdateStats(TimeSpan Latency, TimeSpan Busy, TimeSpan Decode,
    long Bytes, long Pixels, long Copied, int Rectangles);

/// <summary>Live-test knobs for the development CLI. Poll=false stops asking for updates after the first,
/// relying on AutoFrameBufferUpdate (§8.11). Encodings replaces the advertised list. Full asks
/// for every update non-incrementally. Local binds the TCP connection to one of this machine's
/// addresses; the Mac sends UDP media to that address (§10.4).</summary>
internal sealed record Experiment(bool Poll = true, int[]? Encodings = null, bool Full = false, System.Net.IPAddress? Local = null,
    uint Rotations = 0, bool ReuseOffer = false);

/// <summary>Bits per pixel the Mac sends. Bits16 (RGB 5-6-5) roughly halves the bytes of a frame and the
/// Mac's encoding time, at the cost of colour banding.</summary>
public enum PixelDepth { Bits32, Bits16 }

public sealed record ConnectionOptions(string Host, string User, int Port = 5900,
    int LogicalWidth = 1920, int LogicalHeight = 1080, bool Trace = false, PixelDepth Depth = PixelDepth.Bits32,
    bool Media = false, int? RenderWidth = null, int? RenderHeight = null, bool DynamicResolution = false, bool CreateDisplay = true);

/// <summary>A single connection. Await ConnectAsync, then call ReadMessageAsync serially.
/// Frame, layout and cursor callbacks run on the reader. Trace callbacks also run on senders.
/// Input can be sent from other threads after ConnectAsync completes.</summary>
public sealed partial class RfbSession(ConnectionOptions options) : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private readonly SessionInflater inflater = new();
    private readonly Dictionary<uint, CursorShape> cursors = [];
    private readonly Dictionary<string, long> counts = [];
    internal event Action<ushort>? MiscStatusReceived;
    public event Action? UserSessionChanged;
    private Transport io = null!;
    private PixelFormat format;
    private bool started;
    private volatile bool ready, disposed;
    private int reading;
    private readonly Lock lifetime = new();

    private volatile Framebuffer framebuffer = null!;
    public Framebuffer Framebuffer => framebuffer;
    internal string Host => options.Host;
    internal ReadOnlyMemory<byte> ServerNameField { get; private set; }
    internal bool HasApplePrefix => ServerNameField.Length >= 22 && ServerNameField.Span[0] == 0 && ServerNameField.Span[1] == 0;
    internal bool ServerCommandSupported(byte opcode) => HasApplePrefix && opcode < 128 &&
        (ServerNameField.Span[6 + opcode / 8] & (0x80 >> (opcode % 8))) != 0;
    public string DesktopName { get; private set; } = "";
    public string? KeyboardInputSource { get; private set; }
    public IReadOnlyDictionary<string, long> Counts => counts;
    public event Action<string>? Log;
    public event Action<FrameUpdate>? FrameUpdated;
    public event Action<CursorShape>? CursorChanged;
    public event Action<UpdateStats>? UpdateMeasured;
    /// <summary>The Windows TCP stack's current RTT estimate for the RFB control socket, in milliseconds.</summary>
    public double? GetTcpRoundTripTimeMs() =>
        ready && !disposed ? WindowsTcpInfo.RoundTripTimeMs(client.Client) : null;
    internal Experiment Probe { get; set; } = new();

    public async Task ConnectAsync(Func<CancellationToken, ValueTask<string?>> password, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) throw new InvalidOperationException("Session already started.");
        started = true;
        try
        {
            InitialMode.Validate();
            if (Probe.Local is { } local) client.Client.Bind(new System.Net.IPEndPoint(local, 0));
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

    private async Task Negotiate(Transport io, CancellationToken ct)
    {
        var banner = await io.Bytes(12, ct);
        Report($"Server version {Encoding.ASCII.GetString(banner).TrimEnd()}");
        io.TraceRead("ProtocolVersion", 0);
        if (!banner.AsSpan().SequenceEqual(Messages.Banner)) throw new NotSupportedException("Expected RFB 003.889 (macOS Screen Sharing).");
        await io.Send("ProtocolVersion", Messages.Banner, ct);
        long start = io.Received;
        int count = (await io.Bytes(1, ct))[0];
        if (count == 0) throw new InvalidDataException("Server offered no security types (failure list).");
        var types = await io.Bytes(count, ct);
        io.TraceRead("security types", start);
        Report($"Server security types [{string.Join(", ", types)}]");
        if (!types.Contains((byte)33)) throw new NotSupportedException("Server did not offer required security type 33.");
    }

    internal async Task Initialize(Transport transport, RecordLayer recordLayer, CancellationToken ct)
    {
        io = transport;
        io.Records = recordLayer;
        await io.Send("ClientInit", Messages.ClientInit, ct);
        long start = io.Received;
        var init = await io.Bytes(24, ct);
        framebuffer = new(Wire.U16(init), Wire.U16(init, 2));
        format = PixelFormat.Parse(init.AsSpan(4));
        ServerNameField = await io.Bytes(Wire.Size(Wire.U32(init, 20), 1 << 20, "Desktop name"), ct);
        DesktopName = Messages.DesktopName(ServerNameField.Span);
        io.TraceRead("ServerInit", start);
        Report($"ServerInit {Framebuffer.Width}x{Framebuffer.Height} {format} name={DesktopName}");
        // Capability 20 enables MiscStatus, including clipboard notifications.
        var info = Messages.ViewerInfo();
        await io.Send("ViewerInfo", info, ct).ConfigureAwait(false);
        Report($"C→S ViewerInfo {Convert.ToHexString(info)}");
        await io.Send("SetEncryption(1)", Messages.Encryption1, ct);

        // Full duplex: accept the rekey immediately while finishing the cleartext
        // prelude.
        var rekey = FirstRekey(ct);
        try
        {
            await io.Send("SetEncryption(2)", Messages.Encryption2, ct);
        }
        catch
        {
            client.Dispose();
            try { await rekey; } catch (Exception) { /* Preserve the write failure. */ }
            throw;
        }
        await InstallRekey(await rekey, ct);
        Count("message 0x00");
        Count("encoding 0x44f");
        io.TraceRead("FramebufferUpdate (0x44f)", io.Received - 52);
        initialLayoutPending = true;
        if (options.CreateDisplay)
            await io.Send("SetDisplayConfiguration", options.DynamicResolution
                ? Messages.DynamicDisplayConfiguration(InitialMode, Probe.Rotations)
                : Messages.DisplayConfiguration(InitialMode), ct);
        await io.Send("SetEncodings", Messages.SetEncodings(options.Media ? [0x3f2, .. Encodings] : Encodings), ct);
        var wanted = options.Depth == PixelDepth.Bits16 ? Messages.SetPixelFormat565 : Messages.SetPixelFormat;
        if (format.Bits != wanted[4] || !format.Supported)
        {
            await io.Send("SetPixelFormat", wanted, ct);
            format = PixelFormat.Parse(wanted.AsSpan(4));
        }
        format.Validate();
        await RequestUpdate(incremental: false, ct);
        await AutoUpdate(ct);
        ready = true;
    }

    private async Task<byte[]> FirstRekey(CancellationToken ct)
    {
        var header = await io.Bytes(4, ct);
        while (header[0] == 0x14)
        {
            Count("message 0x14");
            await ReadMiscStatus(header, ct);
            header = await io.Bytes(4, ct);
        }
        if (header[0] != 0 || Wire.U16(header, 2) != 1)
            throw new InvalidDataException("Expected a single-rectangle FramebufferUpdate for initial rekey.");
        var rect = await io.Bytes(12, ct);
        if (Wire.U64(rect) != 0 || Wire.U32(rect, 8) != 0x44f)
            throw new InvalidDataException($"Expected initial rekey 0x44f, received encoding 0x{Wire.U32(rect, 8):x}.");
        return await io.Bytes(36, ct);
    }

    private async ValueTask InstallRekey(byte[] data, CancellationToken ct) =>
        Report($"Rekey generation={await io.InstallRekey(data, ct)}");

    private void Report(string text) => Log?.Invoke(text);
    private void Count(string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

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
            await ReadServerMessage(ct).ConfigureAwait(false);
        }
        catch
        {
            // Ends pending clipboard fetches and later calls, which wait on replies this reader would deliver.
            await DisposeAsync();
            throw;
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifetime)
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            foreach (var upload in uploads.Values) upload.Disconnect();
            FailClipboardRequests();
            foreach (var request in layoutRequests) request.Confirmation?.TrySetCanceled();
            layoutRequests.Clear();
        }
        media?.Dispose();
        client.Dispose();
        io?.Dispose();
        inflater.Dispose();
        return ValueTask.CompletedTask;
    }
}
