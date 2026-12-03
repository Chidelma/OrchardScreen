using System.Buffers;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

internal sealed class RecordLayer(byte[] wrapKey) : IDisposable
{
    private readonly Aes cipher = Aes.Create();
    private byte[] wrap = wrapKey.ToArray();
    private byte[] sendIv = [], receiveIv = [];
    private uint sendSequence, receiveSequence, lastInputMicros;
    internal bool Active => sendIv.Length != 0;
    /// <summary>Largest u16 ciphertext length (multiple of 16).</summary>
    internal const int MaxCiphertext = 65520;
    /// <summary>Largest body whose padded record (body + 22, rounded up to 16) fits a u16 length.</summary>
    internal const int MaxBody = MaxCiphertext - 22;

    internal static int EncryptedLength(int bodyLength) => checked((bodyLength + 22 + 15) / 16 * 16);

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

    internal byte[] EncryptedPointerEvent(int x, int y, PointerButtons buttons, int clickCount, uint nowMicros)
    {
        if (!Active) throw new InvalidOperationException("Encrypted input requires an installed record key.");
        if ((uint)clickCount > 7) throw new ArgumentOutOfRangeException(nameof(clickCount));
        Span<byte> block = stackalloc byte[16];
        block.Clear();
        Wire.Put32(block, 6, unchecked(nowMicros - lastInputMicros));
        block[10] = 0xff;
        Messages.WritePointer(block[11..], x, y, buttons);

        byte[] message = new byte[18];
        message[0] = 0x10;
        message[1] = (byte)(1 | clickCount << 1);
        // Install rotates the AES key for both the input ECB block and the outer CBC record.
        cipher.EncryptEcb(block, message.AsSpan(2), PaddingMode.None);
        lastInputMicros = nowMicros;
        return message;
    }

    internal static void ValidateLength(int length)
    {
        if (length < 32 || length > ushort.MaxValue || length % 16 != 0)
            throw new InvalidDataException($"Invalid record ciphertext_len {length}.");
    }

    internal byte[] Encrypt(ReadOnlySpan<byte> body)
    {
        byte[] record = new byte[2 + EncryptedLength(body.Length)];
        Encrypt(body, record);
        return record;
    }

    internal int Encrypt(ReadOnlySpan<byte> body, Span<byte> record)
    {
        int length = EncryptedLength(body.Length);
        ValidateLength(length);
        // Reserve four bytes before the plaintext for the SHA-1 sequence prefix.
        int signedLength = 4 + length;
        byte[]? rented = signedLength <= 512 ? null : ArrayPool<byte>.Shared.Rent(signedLength);
        Span<byte> signed = rented is null ? stackalloc byte[signedLength] : rented.AsSpan(0, signedLength);
        try
        {
            Wire.Put32(signed, 0, sendSequence);
            Wire.Put16(signed, 4, body.Length);
            body.CopyTo(signed[6..]);
            signed.Slice(6 + body.Length, length - body.Length - 22).Clear();
            SHA1.HashData(signed[..^20], signed[^20..]);
            Wire.Put16(record, 0, length);
            cipher.EncryptCbc(signed[4..], sendIv, record.Slice(2, length), PaddingMode.None);
            record.Slice(2 + length - 16, 16).CopyTo(sendIv);
            sendSequence++;
            return 2 + length;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(signed);
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal byte[] Decrypt(ReadOnlySpan<byte> ciphertext)
    {
        ValidateLength(ciphertext.Length);
        byte[] buffer = new byte[4 + ciphertext.Length];
        int size = Decrypt(ciphertext, buffer);
        return buffer.AsSpan(6, size).ToArray();
    }

    /// <summary>Decrypts into buffer[4..4+ciphertext.Length] using buffer[0..4] for the sequence prefix.
    /// The returned body resides at buffer.Slice(6, returnValue).</summary>
    internal int Decrypt(ReadOnlySpan<byte> ciphertext, Span<byte> buffer)
    {
        ValidateLength(ciphertext.Length);
        Span<byte> signed = buffer[..(4 + ciphertext.Length)];
        Wire.Put32(signed, 0, receiveSequence);
        cipher.DecryptCbc(ciphertext, receiveIv, signed[4..], PaddingMode.None);
        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(signed[..^20], digest);
        if (!CryptographicOperations.FixedTimeEquals(digest, signed[^20..]))
            throw new InvalidDataException($"Record integrity failure at receive sequence {receiveSequence}.");
        int size = Wire.U16(signed, 4);
        int filler = ciphertext.Length - size - 22;
        if (filler is < 0 or > 15) throw new InvalidDataException("Invalid record body_len.");
        ciphertext[^16..].CopyTo(receiveIv);
        receiveSequence++;
        return size;
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(wrap);
        CryptographicOperations.ZeroMemory(sendIv);
        CryptographicOperations.ZeroMemory(receiveIv);
        cipher.Dispose();
    }
}
