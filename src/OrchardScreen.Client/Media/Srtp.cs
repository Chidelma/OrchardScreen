using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

internal static class RtpSequence
{
    /// <summary>RFC 3711 §3.3.1: the rollover counter that puts seq closest to the highest index.</summary>
    internal static uint EstimateRoc(ulong highest, ushort seq)
    {
        uint roc = (uint)(highest >> 16);
        ushort last = (ushort)highest;
        if (last < 0x8000) return seq - last > 0x8000 && roc > 0 ? roc - 1 : roc;
        return last - 0x8000 > seq ? roc + 1 : roc;
    }
}

/// <summary>Receiving side of one SRTP key blob (§10.5): AES-256 counter mode, HMAC-SHA1 with an 80-bit
/// tag, RFC 3711 key derivation with a key derivation rate of 0. Tracks the rollover counter and drops
/// repeated RTP packets per SSRC. Use each receiver on a single thread.</summary>
internal sealed class SrtpReceiver : IDisposable
{
    internal const int BlobLength = 46;
    private const int TagLength = 10;
    private readonly Session rtp, rtcp;
    private readonly Dictionary<uint, Stream> streams = [];

    internal SrtpReceiver(ReadOnlySpan<byte> blob)
    {
        if (blob.Length != BlobLength) throw new ArgumentException($"SRTP key blob must be {BlobLength} bytes.", nameof(blob));
        rtp = new(blob[..32], blob[32..], 0);
        rtcp = new(blob[..32], blob[32..], 3);
    }

    /// <summary>Authenticates an SRTP packet, then decrypts it in place. The returned slice excludes the
    /// tag and borrows the input buffer. Rejected packets return an empty slice; an authenticated replay
    /// still reports its 48-bit index, ROC || seq.</summary>
    internal ReadOnlyMemory<byte> UnprotectRtp(Memory<byte> datagram, out bool authenticated, out ulong index)
    {
        authenticated = false;
        index = 0;
        var packet = datagram.Span;
        int header = RtpHeaderLength(packet);
        if (header < 0 || packet.Length < header + TagLength) return default;
        uint ssrc = Wire.U32(packet, 8);
        ushort seq = Wire.U16(packet, 2);
        var body = packet[..^TagLength];
        streams.TryGetValue(ssrc, out var stream);
        // A new stream's sequence numbers start at random, so its first packet seen may already be
        // past a wrap from 65535 to 0.
        uint first = stream?.EstimateRoc(seq) ?? 0;
        uint? roc = null;
        Span<byte> trailer = stackalloc byte[4];
        for (uint candidate = first; candidate <= first + (stream is null ? 1u : 0u); candidate++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(trailer, candidate);
            if (rtp.Verify(body, trailer, packet[^TagLength..])) { roc = candidate; break; }
        }
        if (roc is not uint found) return default;
        authenticated = true;
        index = ((ulong)found << 16) | seq;
        if (stream is null) streams[ssrc] = new(index);
        else if (!stream.Accept(index)) return default;
        rtp.Crypt(body[header..], ssrc, index);
        return datagram[..body.Length];
    }

    /// <summary>Authenticates and decrypts an SRTCP compound packet. Returns the plaintext without the
    /// index word and tag, or null when the tag does not match.</summary>
    internal byte[]? UnprotectRtcp(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 8 + 4 + TagLength) return null;
        var body = packet[..^TagLength];
        if (!rtcp.Verify(body, [], packet[^TagLength..])) return null;
        uint word = Wire.U32(body, body.Length - 4);
        var plain = body[..^4].ToArray();
        if ((word & 0x8000_0000) != 0) rtcp.Crypt(plain.AsSpan(8), Wire.U32(packet, 4), word & 0x7fff_ffff);
        return plain;
    }

    /// <summary>Highest accepted index of one SSRC and a 64-packet replay window below it (RFC 3711 §3.3.2).</summary>
    private sealed class Stream(ulong index)
    {
        private ulong highest = index, window = 1;

        internal uint EstimateRoc(ushort seq) => RtpSequence.EstimateRoc(highest, seq);

        internal bool Accept(ulong index)
        {
            if (index > highest)
            {
                ulong shift = index - highest;
                window = shift >= 64 ? 1 : (window << (int)shift) | 1;
                highest = index;
                return true;
            }
            ulong age = highest - index;
            if (age >= 64 || (window & (1UL << (int)age)) != 0) return false;
            window |= 1UL << (int)age;
            return true;
        }
    }

    internal static bool TryGetRtpPayload(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        int header = RtpHeaderLength(packet);
        if (header < 0) return false;
        int end = packet.Length;
        if ((packet[0] & 0x20) != 0)
        {
            int padding = packet[^1];
            if (padding == 0 || header + padding > end) return false;
            end -= padding;
        }
        payload = packet[header..end];
        return true;
    }

    /// <summary>Fixed header, CSRCs and the header extension; -1 when the packet is not RTP version 2.</summary>
    internal static int RtpHeaderLength(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12 || packet[0] >> 6 != 2) return -1;
        int length = 12 + 4 * (packet[0] & 0x0f);
        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length < length + 4) return -1;
            length += 4 + 4 * Wire.U16(packet, length + 2);
        }
        return length <= packet.Length ? length : -1;
    }

    public void Dispose()
    {
        rtp.Dispose();
        rtcp.Dispose();
    }

    /// <summary>Session keys for one of SRTP (labels 0–2) or SRTCP (labels 3–5).</summary>
    internal sealed class Session : IDisposable
    {
        private readonly Aes cipher = Aes.Create();
        private readonly IncrementalHash hmac;
        private readonly byte[] salt;
        private byte[] workspace = []; // Packet processing is serial within this key session.

        internal Session(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt, byte firstLabel)
        {
            cipher.Key = Derive(masterKey, masterSalt, firstLabel, 32);
            var authKey = Derive(masterKey, masterSalt, (byte)(firstLabel + 1), 20);
            hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, authKey);
            CryptographicOperations.ZeroMemory(authKey);
            salt = Derive(masterKey, masterSalt, (byte)(firstLabel + 2), 14);
        }

        internal bool Verify(ReadOnlySpan<byte> authenticated, ReadOnlySpan<byte> trailer, ReadOnlySpan<byte> tag)
        {
            Span<byte> mac = stackalloc byte[TagLength];
            Sign(authenticated, trailer, mac);
            return CryptographicOperations.FixedTimeEquals(mac, tag);
        }

        internal void Sign(ReadOnlySpan<byte> authenticated, ReadOnlySpan<byte> trailer, Span<byte> tag)
        {
            hmac.AppendData(authenticated);
            hmac.AppendData(trailer);
            Span<byte> mac = stackalloc byte[20];
            hmac.GetHashAndReset(mac);
            mac[..TagLength].CopyTo(tag);
        }

        /// <summary>IV = (salt &lt;&lt; 16) XOR (SSRC &lt;&lt; 64) XOR (index &lt;&lt; 16).</summary>
        internal void Crypt(Span<byte> data, uint ssrc, ulong index)
        {
            Span<byte> iv = stackalloc byte[16];
            salt.CopyTo(iv);
            iv[14..].Clear();
            Wire.Put32(iv, 4, Wire.U32(iv, 4) ^ ssrc);
            BinaryPrimitives.WriteUInt64BigEndian(iv[8..], Wire.U64(iv[8..]) ^ (index << 16));
            Keystream(cipher, iv, data, ref workspace);
        }

        public void Dispose()
        {
            cipher.Dispose();
            hmac.Dispose();
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(workspace);
        }
    }

    /// <summary>RFC 3711 §4.3.1 PRF: x = label &lt;&lt; 48 XOR master salt, keystream from IV x * 2^16.</summary>
    internal static byte[] Derive(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt, byte label, int length)
    {
        using var aes = Aes.Create();
        aes.Key = masterKey.ToArray();
        Span<byte> iv = stackalloc byte[16];
        iv.Clear();
        masterSalt.CopyTo(iv);
        iv[7] ^= label;
        var output = new byte[length];
        Keystream(aes, iv, output);
        return output;
    }

    /// <summary>XORs AES counter-mode keystream into data; the counter is the IV's low 16 bits.</summary>
    internal static void Keystream(Aes aes, ReadOnlySpan<byte> iv, Span<byte> data)
    {
        byte[] workspace = [];
        Keystream(aes, iv, data, ref workspace);
        CryptographicOperations.ZeroMemory(workspace);
    }

    private static void Keystream(Aes aes, ReadOnlySpan<byte> iv, Span<byte> data, ref byte[] workspace)
    {
        if (data.Length > 0x10000 * 16) throw new ArgumentException("SRTP payload exceeds the 16-bit block counter.");
        if (data.IsEmpty) return;
        int padded = (data.Length + 15) & ~15;
        if (workspace.Length < 2 * padded)
        {
            CryptographicOperations.ZeroMemory(workspace);
            workspace = new byte[2 * padded];
        }
        var counters = workspace.AsSpan(0, padded);
        var stream = workspace.AsSpan(padded, padded);
        var prefix = iv[..14];
        ushort first = Wire.U16(iv, 14);
        for (int b = 0; b < padded / 16; b++)
        {
            var block = counters.Slice(b * 16, 16);
            prefix.CopyTo(block);
            BinaryPrimitives.WriteUInt16BigEndian(block[14..], (ushort)(first + b));
        }
        aes.EncryptEcb(counters, stream, PaddingMode.None);
        var words = MemoryMarshal.Cast<byte, Vector<byte>>(data);
        var mask = MemoryMarshal.Cast<byte, Vector<byte>>(stream);
        for (int i = 0; i < words.Length; i++) words[i] ^= mask[i];
        for (int i = words.Length * Vector<byte>.Count; i < data.Length; i++) data[i] ^= stream[i];
    }
}

/// <summary>Sending side of SRTCP for one key blob (§10.5): every compound packet is encrypted, with the
/// E flag and a 31-bit index that starts at zero (RFC 3711 §3.4). Use on a single thread.</summary>
internal sealed class SrtcpSender : IDisposable
{
    private const int TagLength = 10;
    private readonly SrtpReceiver.Session rtcp;
    private uint index;

    internal SrtcpSender(ReadOnlySpan<byte> blob)
    {
        if (blob.Length != SrtpReceiver.BlobLength) throw new ArgumentException($"SRTP key blob must be {SrtpReceiver.BlobLength} bytes.", nameof(blob));
        rtcp = new(blob[..32], blob[32..], 3);
    }

    /// <summary>Protects a plaintext compound RTCP packet, whose first packet carries the sender SSRC.</summary>
    internal byte[] Protect(ReadOnlySpan<byte> compound)
    {
        if (compound.Length < 8) throw new ArgumentException("An RTCP packet has at least 8 bytes.", nameof(compound));
        var packet = new byte[compound.Length + 4 + TagLength];
        compound.CopyTo(packet);
        uint current = index;
        index = (index + 1) & 0x7fff_ffff;
        rtcp.Crypt(packet.AsSpan(8, compound.Length - 8), Wire.U32(packet, 4), current);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(compound.Length), 0x8000_0000 | current);
        rtcp.Sign(packet.AsSpan(0, compound.Length + 4), [], packet.AsSpan(compound.Length + 4));
        return packet;
    }

    public void Dispose() => rtcp.Dispose();
}
