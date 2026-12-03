using System.Diagnostics;

namespace OrchardScreen.Client;

internal sealed class Transport(Stream network, Action<string>? trace) : IDisposable
{
    internal RecordLayer? Records { get; set; }
    private readonly SemaphoreSlim writer = new(1);
    private readonly Lock crypto = new();
    // Sized below the 85 KB LOH threshold while still holding a full 65520-byte record contiguously.
    private readonly byte[] rxBuffer = new byte[81920];
    private readonly byte[] plaintextBuffer = new byte[4 + RecordLayer.MaxCiphertext];
    private readonly byte[] skipBuffer = new byte[8192];
    private byte[] sendBuffer = new byte[512];
    private int rxPos, rxEnd;
    private long lastWireRead;
    private bool closed;
    private ReadOnlyMemory<byte> pending;
    internal long Received { get; private set; }
    /// <summary>Stopwatch timestamp at which the newest record's length prefix arrived.</summary>
    internal long RecordArrived { get; private set; }
    internal bool HasPending => !pending.IsEmpty;

    private async ValueTask EnsureWireAsync(int needed, CancellationToken ct)
    {
        if (rxEnd - rxPos >= needed) return;
        if (rxPos > 0)
        {
            int remaining = rxEnd - rxPos;
            if (remaining > 0) Buffer.BlockCopy(rxBuffer, rxPos, rxBuffer, 0, remaining);
            rxPos = 0;
            rxEnd = remaining;
        }
        while (rxEnd < needed)
        {
            int read = await network.ReadAsync(rxBuffer.AsMemory(rxEnd), ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            lastWireRead = Stopwatch.GetTimestamp();
            rxEnd += read;
        }
    }

    internal async ValueTask ReadAsync(Memory<byte> output, CancellationToken ct)
    {
        int count = output.Length;
        if (Records?.Active != true)
        {
            while (!output.IsEmpty)
            {
                if (rxPos < rxEnd)
                {
                    int n = Math.Min(output.Length, rxEnd - rxPos);
                    rxBuffer.AsSpan(rxPos, n).CopyTo(output.Span);
                    rxPos += n;
                    output = output[n..];
                }
                else if (output.Length >= rxBuffer.Length)
                {
                    await network.ReadExactlyAsync(output, ct).ConfigureAwait(false);
                    lastWireRead = Stopwatch.GetTimestamp();
                    break;
                }
                else
                {
                    rxPos = rxEnd = 0;
                    int read = await network.ReadAsync(rxBuffer, ct).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException();
                    lastWireRead = Stopwatch.GetTimestamp();
                    rxEnd = read;
                }
            }
        }
        else while (!output.IsEmpty)
        {
            if (pending.IsEmpty)
            {
                await EnsureWireAsync(2, ct).ConfigureAwait(false);
                RecordArrived = lastWireRead;
                int length = Wire.U16(rxBuffer, rxPos);
                rxPos += 2;
                RecordLayer.ValidateLength(length);
                await EnsureWireAsync(length, ct).ConfigureAwait(false);
                lock (crypto)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    int size = Records.Decrypt(rxBuffer.AsSpan(rxPos, length), plaintextBuffer);
                    pending = plaintextBuffer.AsMemory(6, size);
                }
                rxPos += length;
                trace?.Invoke($"S→C record ciphertext={length} body={pending.Length}");
            }
            int n = Math.Min(output.Length, pending.Length);
            pending[..n].CopyTo(output);
            pending = pending[n..];
            output = output[n..];
        }
        Received += count;
    }

    internal async ValueTask<byte[]> Bytes(int count, CancellationToken ct)
    {
        byte[] data = new byte[count];
        await ReadAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    internal async ValueTask Skip(uint count, CancellationToken ct)
    {
        while (count > 0)
        {
            int n = (int)Math.Min(count, (uint)skipBuffer.Length);
            await ReadAsync(skipBuffer.AsMemory(0, n), ct).ConfigureAwait(false);
            count -= (uint)n;
        }
    }

    internal async ValueTask<uint> InstallRekey(byte[] body, CancellationToken ct)
    {
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (crypto)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                return Records!.Install(body);
            }
        }
        finally { writer.Release(); }
    }

    internal async ValueTask Send(string name, byte[] body, CancellationToken ct,
        (string Name, byte[] Body)? next = null, bool finishWrite = false)
    {
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (next is { } second) await WriteBatch([body, second.Body], ct).ConfigureAwait(false);
            // Clipboard deadlines can abandon the lock wait. A partial record would close the session.
            else await WriteRecord(body, finishWrite ? CancellationToken.None : ct).ConfigureAwait(false);
        }
        finally { writer.Release(); }
        trace?.Invoke($"C→S {name} length={body.Length}");
        if (next is { } sent) trace?.Invoke($"C→S {sent.Name} length={sent.Body.Length}");
    }

    private bool dragPressed;
    internal async ValueTask SendEncryptedPointer(int x, int y, PointerButtons buttons, CancellationToken ct)
    {
        // Order timestamps by actual send order and exclude InstallRekey until both layers are written.
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            byte[] body;
            lock (crypto)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                uint micros = unchecked((uint)(Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMicrosecond));
                int clickCount = dragPressed || buttons == PointerButtons.Left ? 1 : 0;
                body = Records!.EncryptedPointerEvent(x, y, buttons, clickCount, micros);
            }
            await WriteRecord(body, ct).ConfigureAwait(false);
            dragPressed = buttons == PointerButtons.Left;
        }
        finally { writer.Release(); }
        trace?.Invoke("C→S EncryptedPointerEvent length=18");
    }

    /// <summary>Send each body as its own record, all in one network write.</summary>
    internal async ValueTask SendBatch(string name, IReadOnlyList<byte[]> bodies, CancellationToken ct, bool finishWrite = false, Action? beginWrite = null)
    {
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            beginWrite?.Invoke();
            await WriteBatch(bodies, finishWrite ? CancellationToken.None : ct).ConfigureAwait(false);
        }
        finally { writer.Release(); }
        trace?.Invoke($"C→S {name} x{bodies.Count}");
    }

    private async ValueTask WriteBatch(IReadOnlyList<byte[]> bodies, CancellationToken ct)
    {
        // Holding the writer keeps Active stable: a rekey also waits for it.
        if (Records?.Active != true || bodies.Any(body => body.Length > RecordLayer.MaxBody))
        {
            foreach (var body in bodies) await WriteRecord(body, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            int total = 0;
            lock (crypto)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                int needed = 0;
                foreach (var body in bodies) needed += 2 + RecordLayer.EncryptedLength(body.Length);
                if (sendBuffer.Length < needed) sendBuffer = new byte[needed];
                foreach (var body in bodies) total += Records!.Encrypt(body, sendBuffer.AsSpan(total));
            }
            await network.WriteAsync(sendBuffer.AsMemory(0, total), ct).ConfigureAwait(false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private async ValueTask WriteRecord(byte[] body, CancellationToken ct)
    {
        try
        {
            // A message larger than one record continues in the following records.
            int offset = 0;
            do
            {
                int written = 0;
                bool encrypted;
                lock (crypto)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    encrypted = Records?.Active == true;
                    if (encrypted)
                    {
                        int chunk = Math.Min(body.Length - offset, RecordLayer.MaxBody);
                        int needed = 2 + RecordLayer.EncryptedLength(chunk);
                        if (sendBuffer.Length < needed) sendBuffer = new byte[needed];
                        written = Records!.Encrypt(body.AsSpan(offset, chunk), sendBuffer);
                        offset += chunk;
                    }
                    else offset = body.Length;
                }
                await network.WriteAsync(encrypted ? sendBuffer.AsMemory(0, written) : body, ct).ConfigureAwait(false);
            } while (offset < body.Length);
        }
        catch
        {
            // The IV and sequence may have advanced and part of the record may be on the wire.
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (crypto)
        {
            if (closed) return;
            closed = true;
            Records?.Dispose();
        }
        network.Dispose();
    }

    internal void TraceRead(string name, long start) => trace?.Invoke($"S→C {name} length={Received - start}");
}
