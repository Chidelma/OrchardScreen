using System.Text.Json;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

// JSON Lines record of a relay session. Authentication packets are logged by length only. SRTP key
// blobs in a MediaStreamOptions offer (§10.3) are zeroed, along with any later copy of them, so the
// capture shows the offer's structure but cannot decrypt the media. Records up to SmallRecord bytes are
// always logged in full; larger ones only until the direction's HexBudget is spent. With a key file,
// each offer's key blobs are also written there, labelled, so a packet capture of that session can be
// decrypted; the JSON Lines capture stays redacted.
internal sealed class Capture : IDisposable
{
    internal const int KeyLength = 46;
    private const int SmallRecord = 4096;
    private const long HexBudget = 8L << 20;
    private readonly StreamWriter writer;
    private readonly StreamWriter? keyWriter;
    private readonly Lock gate = new();
    private readonly List<byte[]> keys = [];
    private readonly Dictionary<string, long> hexBytes = [];

    internal Capture(string path, string? keyPath = null)
    {
        writer = OpenAppend(path);
        if (keyPath is null) return;
        try { keyWriter = OpenAppend(keyPath); }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static StreamWriter OpenAppend(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };

    internal void Event(int conn, string text)
    {
        Console.Error.WriteLine($"[{conn}] {text}");
        Write($"\"conn\":{conn},\"phase\":\"event\",\"text\":{JsonSerializer.Serialize(text)}");
    }

    internal void Clear(int conn, string dir, string name, ReadOnlySpan<byte> bytes, bool hex = true) =>
        Write($"\"conn\":{conn},\"dir\":\"{dir}\",\"phase\":\"clear\",\"name\":\"{name}\",\"len\":{bytes.Length}" +
              (hex ? $",\"hex\":\"{Convert.ToHexStringLower(bytes)}\"" : ""));

    /// <summary>Logs one decrypted record body; redacts key blobs in place first.</summary>
    internal void Record(int conn, string dir, long seq, Span<byte> body)
    {
        string? hex = null;
        lock (gate)
        {
            if (dir == "C>S") CollectOfferKeys(body);
            Redact(body);
            long used = hexBytes.GetValueOrDefault(dir);
            if (body.Length <= SmallRecord) hex = Convert.ToHexStringLower(body);
            else if (used + body.Length <= HexBudget)
            {
                hexBytes[dir] = used + body.Length;
                hex = Convert.ToHexStringLower(body);
            }
        }
        Write($"\"conn\":{conn},\"dir\":\"{dir}\",\"phase\":\"record\",\"seq\":{seq},\"len\":{body.Length}" +
              (hex is null ? "" : $",\"hex\":\"{hex}\""));
    }

    /// <summary>Offer layout (§10.3): lengths at +0x0a/+0x0c/+0x0e, audio keys at +0x24, audio offer at
    /// +0x80, then per video stream two keys followed by its offer. The native offer starts `1c 00`
    /// (u8 type, u8 padding), not the u16 0x001c the document describes.</summary>
    private void CollectOfferKeys(Span<byte> body)
    {
        if (body.Length < 0x80 || body[0] != 0x1c || body[1] != 0) return;
        int audio = Wire.U16(body, 0x0a), video1 = Wire.U16(body, 0x0c), video2 = Wire.U16(body, 0x0e);
        List<(string Label, int Offset)> offsets = [("audio key1", 0x24), ("audio key2", 0x52)];
        int p = 0x80 + audio;
        offsets.AddRange([("video1 key1", p), ("video1 key2", p + KeyLength)]);
        p += 2 * KeyLength + video1;
        if (video2 > 0) offsets.AddRange([("video2 key1", p), ("video2 key2", p + KeyLength)]);
        foreach (var (label, offset) in offsets)
            if (offset + KeyLength <= body.Length && body.Slice(offset, KeyLength).IndexOfAnyExcept((byte)0) >= 0)
            {
                keys.Add(body.Slice(offset, KeyLength).ToArray());
                keyWriter?.WriteLine($"{{\"t\":\"{DateTimeOffset.Now:O}\",\"key\":\"{label}\",\"hex\":\"{Convert.ToHexStringLower(body.Slice(offset, KeyLength))}\"}}");
            }
    }

    private void Redact(Span<byte> body)
    {
        foreach (var key in keys)
            for (int at; (at = body.IndexOf(key)) >= 0;)
                body.Slice(at, KeyLength).Clear();
    }

    private void Write(string fields)
    {
        string line = $"{{\"t\":\"{DateTimeOffset.Now:O}\",{fields}}}";
        lock (gate) writer.WriteLine(line);
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var key in keys) Array.Clear(key);
            keyWriter?.Dispose();
            writer.Dispose();
        }
    }
}
