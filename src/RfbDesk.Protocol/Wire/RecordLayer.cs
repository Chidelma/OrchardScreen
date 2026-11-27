using System.Security.Cryptography;

namespace RfbDesk.Protocol;

internal sealed class RecordLayer(byte[] wrapKey) : IDisposable
{
    private readonly Aes cipher = Aes.Create();
    private byte[] wrap = wrapKey.ToArray();
    private byte[] sendIv = [], receiveIv = [];
    private uint sendSequence, receiveSequence;
    internal bool Active => sendIv.Length != 0;
    /// <summary>Largest body whose padded record (body + 22, rounded up to 16) fits a u16 length.</summary>
    internal const int MaxBody = 65520 - 22;

    internal uint Install(ReadOnlySpan<byte> body)
    {
        if (body.Length != 36) throw new InvalidDataException("Invalid rekey body.");
        cipher.Key = wrap;
        var next = cipher.DecryptEcb(body[4..], PaddingMode.None);
        CryptographicOperations.ZeroMemory(wrap);
        wrap = next[..16];
        cipher.Key = wrap;
        sendIv = next[16..];
        receiveIv = next[16..];
        CryptographicOperations.ZeroMemory(next);
        return Wire.U32(body);
    }

    internal static void ValidateLength(int length)
    {
        if (length < 32 || length > ushort.MaxValue || length % 16 != 0)
            throw new InvalidDataException($"Invalid record ciphertext_len {length}.");
    }

    internal byte[] Encrypt(ReadOnlySpan<byte> body)
    {
        int length = checked((body.Length + 22 + 15) / 16 * 16);
        ValidateLength(length);
        // Reserve four bytes before the plaintext for the SHA-1 sequence prefix.
        byte[] signed = new byte[4 + length];
        Wire.Put32(signed, 0, sendSequence);
        Wire.Put16(signed, 4, body.Length);
        body.CopyTo(signed.AsSpan(6));
        SHA1.HashData(signed.AsSpan(0, signed.Length - 20), signed.AsSpan(^20));
        byte[] record = new byte[2 + length];
        Wire.Put16(record, 0, length);
        cipher.EncryptCbc(signed.AsSpan(4), sendIv, record.AsSpan(2), PaddingMode.None);
        record.AsSpan(^16).CopyTo(sendIv);
        sendSequence++;
        return record;
    }

    internal byte[] Decrypt(ReadOnlySpan<byte> ciphertext)
    {
        ValidateLength(ciphertext.Length);
        byte[] signed = new byte[4 + ciphertext.Length];
        Wire.Put32(signed, 0, receiveSequence);
        cipher.DecryptCbc(ciphertext, receiveIv, signed.AsSpan(4), PaddingMode.None);
        var digest = SHA1.HashData(signed.AsSpan(0, signed.Length - 20));
        if (!CryptographicOperations.FixedTimeEquals(digest, signed.AsSpan(^20)))
            throw new InvalidDataException($"Record integrity failure at receive sequence {receiveSequence}.");
        int size = Wire.U16(signed, 4);
        int filler = ciphertext.Length - size - 22;
        if (filler is < 0 or > 15) throw new InvalidDataException("Invalid record body_len.");
        ciphertext[^16..].CopyTo(receiveIv);
        receiveSequence++;
        return signed.AsSpan(6, size).ToArray();
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(wrap);
        cipher.Dispose();
    }
}
