using System.Buffers.Binary;
using System.Security.Cryptography;

namespace OrchardScreen.Client.Tests;

internal static class SrtpSender
{
    // Independent of SrtpReceiver.Session: header, AES-CM payload, then HMAC-SHA1-80 over packet || ROC.
    internal static byte[] Protect(ReadOnlySpan<byte> key, ushort seq, uint roc, uint ssrc, byte[] payload,
        bool marker = false, uint timestamp = 0, byte payloadType = 100)
    {
        var cipherKey = SrtpReceiver.Derive(key[..32], key[32..], 0, 32);
        var authKey = SrtpReceiver.Derive(key[..32], key[32..], 1, 20);
        var salt = SrtpReceiver.Derive(key[..32], key[32..], 2, 14);
        var packet = new byte[12 + payload.Length];
        packet[0] = 0x80;
        packet[1] = (byte)(payloadType | (marker ? 0x80 : 0));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), seq);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), ssrc);
        payload.CopyTo(packet, 12);
        var iv = new byte[16];
        salt.CopyTo(iv, 0);
        var ssrcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(ssrcBytes, ssrc);
        for (int i = 0; i < 4; i++) iv[4 + i] ^= ssrcBytes[i];
        ulong index = ((ulong)roc << 16) | seq;
        for (int i = 0; i < 6; i++) iv[8 + i] ^= (byte)(index >> (8 * (5 - i)));
        using var aes = Aes.Create();
        aes.Key = cipherKey;
        SrtpReceiver.Keystream(aes, iv, packet.AsSpan(12));
        var rocBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rocBytes, roc);
        var tag = HMACSHA1.HashData(authKey, (byte[])[.. packet, .. rocBytes]);
        return [.. packet, .. tag[..10]];
    }
}
