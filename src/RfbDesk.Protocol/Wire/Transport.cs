namespace RfbDesk.Protocol;

internal sealed class Transport(Stream network, Action<string>? trace)
{
    internal RecordLayer? Records { get; set; }
    private ReadOnlyMemory<byte> pending;
    internal long Received { get; private set; }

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
                int length = Wire.U16(prefix);
                RecordLayer.ValidateLength(length);
                byte[] ciphertext = new byte[length];
                await network.ReadExactlyAsync(ciphertext, ct);
                pending = Records.Decrypt(ciphertext);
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

    internal async ValueTask Send(string name, byte[] body, CancellationToken ct)
    {
        byte[] data = Records?.Active == true ? Records.Encrypt(body) : body;
        await network.WriteAsync(data, ct);
        trace?.Invoke($"C→S {name} length={body.Length}");
    }

    internal void TraceRead(string name, long start) => trace?.Invoke($"S→C {name} length={Received - start}");
}
