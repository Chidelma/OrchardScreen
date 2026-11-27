namespace RfbDesk.Protocol;

internal sealed class Transport(Stream network, Action<string>? trace) : IDisposable
{
    internal RecordLayer? Records { get; set; }
    private readonly SemaphoreSlim writer = new(1);
    private readonly Lock crypto = new();
    private bool closed;
    private ReadOnlyMemory<byte> pending;
    internal long Received { get; private set; }
    /// <summary>Stopwatch timestamp at which the newest record's length prefix arrived.</summary>
    internal long RecordArrived { get; private set; }
    internal bool HasPending => !pending.IsEmpty;

    internal async ValueTask ReadAsync(Memory<byte> output, CancellationToken ct)
    {
        int count = output.Length;
        if (Records?.Active != true)
            await network.ReadExactlyAsync(output, ct);
        else while (!output.IsEmpty)
        {
            if (pending.IsEmpty)
            {
                byte[] prefix = new byte[2];
                await network.ReadExactlyAsync(prefix, ct);
                RecordArrived = System.Diagnostics.Stopwatch.GetTimestamp();
                int length = Wire.U16(prefix);
                RecordLayer.ValidateLength(length);
                byte[] ciphertext = new byte[length];
                await network.ReadExactlyAsync(ciphertext, ct);
                lock (crypto) pending = Records.Decrypt(ciphertext);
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
        await ReadAsync(data, ct);
        return data;
    }

    internal async ValueTask Skip(uint count, CancellationToken ct)
    {
        var scratch = new byte[Math.Min(count, 8192)];
        while (count > 0)
        {
            int n = (int)Math.Min(count, (uint)scratch.Length);
            await ReadAsync(scratch.AsMemory(0, n), ct);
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
        (string Name, byte[] Body)? next = null)
    {
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            await WriteRecord(body, ct).ConfigureAwait(false);
            if (next is { } second) await WriteRecord(second.Body, ct).ConfigureAwait(false);
        }
        finally { writer.Release(); }
        trace?.Invoke($"C→S {name} length={body.Length}");
        if (next is { } sent) trace?.Invoke($"C→S {sent.Name} length={sent.Body.Length}");
    }

    private async ValueTask WriteRecord(byte[] body, CancellationToken ct)
    {
        try
        {
            // A message larger than one record continues in the following records.
            int offset = 0;
            do
            {
                byte[] data;
                lock (crypto)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (Records?.Active != true) (data, offset) = (body, body.Length);
                    else
                    {
                        int size = Math.Min(body.Length - offset, RecordLayer.MaxBody);
                        data = Records.Encrypt(body.AsSpan(offset, size));
                        offset += size;
                    }
                }
                await network.WriteAsync(data, ct).ConfigureAwait(false);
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
