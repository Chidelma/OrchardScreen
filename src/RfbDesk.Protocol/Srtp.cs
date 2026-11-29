using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RfbDesk.Protocol;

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

    /// <summary>Authenticates and decrypts an SRTP packet. Returns the plaintext packet without its tag,
    /// or null when the tag does not match or the packet repeats one already accepted.</summary>
    internal byte[]? UnprotectRtp(ReadOnlySpan<byte> packet) => UnprotectRtp(packet, out _, out _);

    /// <summary>Index is the packet's 48-bit SRTP index, ROC || seq, once accepted.</summary>
    internal byte[]? UnprotectRtp(ReadOnlySpan<byte> packet, out bool authenticated, out ulong index)
    {
        authenticated = false;
        index = 0;
        int header = RtpHeaderLength(packet);
        if (header < 0 || packet.Length < header + TagLength) return null;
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
        if (roc is not uint found) return null;
        authenticated = true;
        index = ((ulong)found << 16) | seq;
        if (stream is null) streams[ssrc] = new(index);
        else if (!stream.Accept(index)) return null;
        var plain = body.ToArray();
        rtp.Crypt(plain.AsSpan(header), ssrc, index);
        return plain;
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

        /// <summary>RFC 3711 §3.3.1: the ROC that puts seq closest to the highest index.</summary>
        internal uint EstimateRoc(ushort seq)
        {
            uint roc = (uint)(highest >> 16);
            ushort last = (ushort)highest;
            if (last < 0x8000) return seq - last > 0x8000 && roc > 0 ? roc - 1 : roc;
            return last - 0x8000 > seq ? roc + 1 : roc;
        }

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
            Span<byte> mix = stackalloc byte[16];
            // The 48-bit index lands in bytes 8..13; the SSRC then fills 4..7.
            BinaryPrimitives.WriteUInt64BigEndian(mix[6..], index);
            BinaryPrimitives.WriteUInt32BigEndian(mix[4..], ssrc);
            for (int i = 0; i < 16; i++) iv[i] ^= mix[i];
            Keystream(cipher, iv, data);
        }

        public void Dispose()
        {
            cipher.Dispose();
            hmac.Dispose();
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    /// <summary>RFC 3711 §4.3.1 PRF: x = label &lt;&lt; 48 XOR master salt, keystream from IV x * 2^16.</summary>
    internal static byte[] Derive(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt, byte label, int length)
    {
        using var aes = Aes.Create();
        aes.Key = masterKey.ToArray();
        Span<byte> iv = stackalloc byte[16];
        masterSalt.CopyTo(iv);
        iv[7] ^= label;
        var output = new byte[length];
        Keystream(aes, iv, output);
        return output;
    }

    /// <summary>XORs AES counter-mode keystream into data; the counter is the IV's low 16 bits.</summary>
    internal static void Keystream(Aes aes, ReadOnlySpan<byte> iv, Span<byte> data)
    {
        int blocks = (data.Length + 15) / 16;
        if (blocks > 0x10000) throw new ArgumentException("SRTP payload exceeds the 16-bit block counter.");
        var counters = new byte[blocks * 16];
        for (int b = 0; b < blocks; b++)
        {
            var block = counters.AsSpan(b * 16, 16);
            iv.CopyTo(block);
            BinaryPrimitives.WriteUInt16BigEndian(block[14..], (ushort)(Wire.U16(iv, 14) + b));
        }
        var stream = aes.EncryptEcb(counters, PaddingMode.None);
        for (int i = 0; i < data.Length; i++) data[i] ^= stream[i];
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
