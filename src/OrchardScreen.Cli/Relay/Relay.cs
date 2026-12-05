using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

// Development relay between a native Screen Sharing client and this Mac's own screensharingd. It accepts
// the client as a type-33 server, signs in upstream with the same account, and forwards each record
// re-encrypted, writing the plaintext to a capture. Both ends must be this machine, and the relay needs the
// account's password, so it can only observe the owner's own sessions.
internal sealed class Relay(IPEndPoint upstream, string user, string password, Capture capture, RSA rsa, int iterations = 50_000)
{
    internal const string Usage = "orchardscreen-cli relay --listen <ip:port> --upstream <ip:port> --user <name> --capture <file.jsonl> [--media-keys <file.jsonl>]";
    internal static async Task<int> Run(string[] args, Func<CancellationToken, ValueTask<string?>> getPassword)
    {
        IPEndPoint? listen = null, upstream = null;
        string? user = null, path = null, keyPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {option}.");
            switch (option)
            {
                case "--listen": listen = IPEndPoint.Parse(Value()); break;
                case "--upstream": upstream = IPEndPoint.Parse(Value()); break;
                case "--user": user = Value(); break;
                case "--capture": path = Value(); break;
                case "--media-keys": keyPath = Value(); break;
                default: throw Program.UnknownOption(option, Usage);
            }
        }
        if (listen is null || upstream is null || string.IsNullOrWhiteSpace(user) || path is null) throw new ArgumentException(Usage);
        if (keyPath != null && string.Equals(CanonicalPath(path), CanonicalPath(keyPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--media-keys must differ from --capture.");
        if (!IsLocal(listen.Address) || !IsLocal(upstream.Address))
            throw new ArgumentException("--listen and --upstream must both be addresses of this machine.");

        using var cancel = new CancellationTokenSource();
        string password = await getPassword(cancel.Token) ?? throw new OperationCanceledException("No password.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (keyPath != null && Path.GetDirectoryName(Path.GetFullPath(keyPath)) is { Length: > 0 } keyDir)
            Directory.CreateDirectory(keyDir);
        using var capture = new Capture(path, keyPath);
        using var rsa = LoadKey(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "relay-rsa.pem"));
        var relay = new Relay(upstream, user, password, capture, rsa);
        var listener = new TcpListener(listen);
        listener.Start();
        capture.Event(0, $"listening on {listen}, upstream {upstream}, capture {Path.GetFullPath(path)}");
        ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += interrupt;
        try
        {
            for (int conn = 1; ; conn++)
            {
                using var client = await listener.AcceptTcpClientAsync(cancel.Token);
                await relay.Serve(client, conn, cancel.Token);
            }
        }
        catch (OperationCanceledException) { return 0; }
        finally { Console.CancelKeyPress -= interrupt; listener.Stop(); }
    }

    /// <summary>Screen Sharing.app caches a server's RSA key per address and later skips the key request,
    /// so the relay keeps one key across restarts.</summary>
    private static RSA LoadKey(string path)
    {
        var rsa = RSA.Create(2048);
        if (File.Exists(path)) rsa.ImportFromPem(File.ReadAllText(path));
        else
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var writer = new StreamWriter(new FileStream(path, options));
            writer.Write(rsa.ExportRSAPrivateKeyPem());
        }
        return rsa;
    }

    private static string CanonicalPath(string path)
    {
        string full = Path.GetFullPath(path);
        var tail = new Stack<string>();
        string? probe = full;
        while (!string.IsNullOrEmpty(probe) && !File.Exists(probe) && !Directory.Exists(probe) &&
            new FileInfo(probe).LinkTarget is null)
        {
            string? parent = Path.GetDirectoryName(probe);
            if (parent is null || parent == probe) break;
            tail.Push(Path.GetFileName(probe));
            probe = parent;
        }
        string resolved = probe ?? full;
        if (File.Exists(resolved) || new FileInfo(resolved).LinkTarget is not null)
            resolved = File.ResolveLinkTarget(resolved, returnFinalTarget: true)?.FullName ?? resolved;
        else if (Directory.Exists(resolved))
            resolved = Directory.ResolveLinkTarget(resolved, returnFinalTarget: true)?.FullName ?? resolved;
        while (tail.TryPop(out string? part)) resolved = Path.Combine(resolved, part);
        return Path.GetFullPath(resolved);
    }

    private static bool IsLocal(IPAddress address) => IPAddress.IsLoopback(address) ||
        NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Any(u => u.Address.Equals(address));

    /// <summary>Relays one downstream connection until either side closes. Failures are logged, not thrown.</summary>
    internal async Task Serve(TcpClient down, int conn, CancellationToken ct)
    {
        capture.Event(conn, $"client connected from {down.Client.RemoteEndPoint}");
        down.NoDelay = true;
        var ds = down.GetStream();
        byte[] downWrap;
        try { downWrap = await new Type33Server(user, password, rsa, iterations).Accept(ds, ct); }
        catch (EndOfStreamException) { capture.Event(conn, "client closed during the handshake (probe connection)"); return; }
        catch (Exception e) when (e is not OperationCanceledException) { capture.Event(conn, $"downstream authentication failed: {e.Message}"); return; }
        capture.Event(conn, "downstream authenticated");

        using var up = new TcpClient { NoDelay = true };
        using var links = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await up.ConnectAsync(upstream, ct);
            var us = up.GetStream();
            byte[] upWrap = await SignIn(us, conn, ct);
            using var upRecords = new RecordLayer(upWrap);
            using var downRecords = new RecordLayer(downWrap);
            byte[] downRekey = RekeyBody(downWrap);
            CryptographicOperations.ZeroMemory(upWrap);
            CryptographicOperations.ZeroMemory(downWrap);

            var init = await Type33Server.Read(ds, 1, ct);
            capture.Clear(conn, "C>S", "ClientInit", init);
            await us.WriteAsync(init, ct);
            var serverInit = await Type33Server.Read(us, 24, ct);
            var name = await Type33Server.Read(us, Wire.Size(Wire.U32(serverInit, 20), 1 << 20, "Desktop name"), ct);
            byte[] fullInit = [.. serverInit, .. name];
            capture.Clear(conn, "S>C", "ServerInit", fullInit);
            await ds.WriteAsync(fullInit, ct);

            var toServer = ClientToServer(ds, us, downRecords, upRecords, conn, links.Token);
            var toClient = ServerToClient(us, ds, upRecords, downRecords, downRekey, conn, links.Token);
            var first = await Task.WhenAny(toServer, toClient);
            links.Cancel();
            down.Close();
            up.Close();
            await Task.WhenAll(Quiet(toServer), Quiet(toClient));
            await first; // Surface the reason the session ended.
            capture.Event(conn, "session closed");
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or SocketException or InvalidDataException
            or CryptographicException or OperationCanceledException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
        {
            capture.Event(conn, $"session ended: {e.GetType().Name}: {e.Message}");
            if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
        }
    }

    private static async Task Quiet(Task task)
    {
        try { await task; } catch (Exception) { /* The first task to finish reports the reason. */ }
    }

    private async Task<byte[]> SignIn(NetworkStream us, int conn, CancellationToken ct)
    {
        // Transport only carries the cleartext handshake. The Mac sends nothing after SecurityResult until it
        // reads ClientInit, so no bytes are left in its buffer when the relay switches to the raw stream.
        var io = new Transport(us, null);
        if (!(await io.Bytes(12, ct)).AsSpan().SequenceEqual(Messages.Banner)) throw new InvalidDataException("Upstream is not RFB 003.889.");
        await io.Send("ProtocolVersion", Messages.Banner, ct);
        var types = await io.Bytes((await io.Bytes(1, ct))[0], ct);
        if (!types.Contains((byte)33)) throw new InvalidDataException("Upstream did not offer type 33.");
        byte[] wrap = await Type33.Authenticate(io, user, _ => ValueTask.FromResult<string?>(password), _ => { }, ct);
        capture.Event(conn, "upstream authenticated");
        return wrap;
    }

    /// <summary>A fresh key and IV, AES-128-ECB wrapped under the current wrap key (§6.2.1); the u32
    /// generation in front is filled in from the upstream rekey.</summary>
    internal static byte[] RekeyBody(byte[] wrap)
    {
        using var aes = Aes.Create();
        aes.Key = wrap;
        byte[] next = RandomNumberGenerator.GetBytes(32);
        byte[] body = [0, 0, 0, 0, .. aes.EncryptEcb(next, PaddingMode.None)];
        CryptographicOperations.ZeroMemory(next);
        return body;
    }

    /// <summary>Cleartext client messages (§5.4–§5.7) are forwarded as-is until SetEncryption(2), then records.</summary>
    private async Task ClientToServer(Stream ds, Stream us, RecordLayer from, RecordLayer to, int conn, CancellationToken ct)
    {
        while (true)
        {
            var head = await Type33Server.Read(ds, 4, ct);
            int rest = head[0] switch
            {
                0x21 => Wire.U16(head, 2),                       // ViewerInfo
                0x12 => Wire.U16(head, 2) switch { 1 => 8, 2 => 4, var c => throw new InvalidDataException($"SetEncryption command {c}.") },
                0x0a => 0,                                       // SetMode
                0x02 => Wire.U16(head, 2) * 4,                   // SetEncodings
                var t => throw new InvalidDataException($"Unexpected cleartext client message 0x{t:x2}."),
            };
            byte[] message = [.. head, .. await Type33Server.Read(ds, rest, ct)];
            capture.Clear(conn, "C>S", $"0x{head[0]:x2}", message);
            await us.WriteAsync(message, ct);
            if (head[0] == 0x12 && Wire.U16(head, 2) == 2) break;
        }
        await Records(ds, us, from, to, "C>S", conn, ct);
    }

    /// <summary>The first server message after ServerInit is the 0x44f rekey (§6.1); records follow.</summary>
    private async Task ServerToClient(Stream us, Stream ds, RecordLayer from, RecordLayer to, byte[] downRekey, int conn, CancellationToken ct)
    {
        var head = await Type33Server.Read(us, 16, ct);
        if (head[0] != 0 || Wire.U16(head, 2) != 1 || Wire.U64(head.AsSpan(4)) != 0 || Wire.U32(head, 12) != 0x44f)
            throw new InvalidDataException("Expected the 0x44f rekey after ServerInit.");
        var body = await Type33Server.Read(us, 36, ct);
        uint generation;
        lock (from) generation = from.Install(body);
        Wire.Put32(downRekey, 0, generation);
        lock (to) to.Install(downRekey);
        capture.Event(conn, $"rekey generation={generation} installed on both sides");
        await ds.WriteAsync((byte[])[.. head, .. downRekey], ct);
        await Records(us, ds, from, to, "S>C", conn, ct);
    }

    private async Task Records(Stream source, Stream sink, RecordLayer from, RecordLayer to, string dir, int conn, CancellationToken ct)
    {
        byte[] length = new byte[2];
        byte[] ciphertext = new byte[RecordLayer.MaxCiphertext];
        byte[] plain = new byte[4 + RecordLayer.MaxCiphertext];
        byte[] output = new byte[2 + RecordLayer.MaxCiphertext];
        for (long seq = 0; ; seq++)
        {
            try { await source.ReadExactlyAsync(length, ct); }
            catch (EndOfStreamException) { capture.Event(conn, $"{dir} source closed"); return; }
            int size = Wire.U16(length);
            RecordLayer.ValidateLength(size);
            await source.ReadExactlyAsync(ciphertext.AsMemory(0, size), ct);
            int bodyLength;
            lock (from) bodyLength = from.Decrypt(ciphertext.AsSpan(0, size), plain);
            int written;
            // Encrypt before logging: the capture redacts key blobs in place.
            lock (to) written = to.Encrypt(plain.AsSpan(6, bodyLength), output);
            capture.Record(conn, dir, seq, plain.AsSpan(6, bodyLength));
            await sink.WriteAsync(output.AsMemory(0, written), ct);
        }
    }
}
