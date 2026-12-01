using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

// Server side of type-33 authentication (§4.2.4), used by the relay to accept the configured account.
// The key pair and SRP salt are the relay's own, so the client sees a different server key than the Mac's.
internal sealed class Type33Server(string user, string password, RSA rsa, int iterations = 50_000)
{
    internal const string Options = "mda=SHA-512,replay_detection,conf+int=ChaCha20-Poly1305,kdf=SALTED-SHA512-PBKDF2";
    private static readonly Srp Group = new(Type33.AppleModulus, [5], HashAlgorithmName.SHA512);

    /// <summary>Runs the handshake from the server banner through SecurityResult; returns the wrap key.</summary>
    internal async Task<byte[]> Accept(Stream s, CancellationToken ct)
    {
        await s.WriteAsync(Messages.Banner, ct);
        if (!(await Read(s, 12, ct)).AsSpan().SequenceEqual(Messages.Banner))
            throw new InvalidDataException("Client did not answer RFB 003.889.");
        // The Mac's own list, in its order. Offered only type 33, Screen Sharing.app closes the session at once.
        await s.WriteAsync(new byte[] { 4, 30, 33, 36, 35 }, ct);
        if ((await Read(s, 1, ct))[0] != 33) throw new InvalidDataException("Client did not select type 33.");

        var packet = await ReadPacket(s, ct);
        if (Authtype(packet) == 0)
        {
            await s.WriteAsync(KeyResponse(rsa), ct);
            packet = await ReadPacket(s, ct);
        }
        string name = Identity(packet);
        if (name != user)
        {
            await Reject(s, ct);
            throw new AuthenticationException($"Client user {name} does not match --user.");
        }

        byte[] salt = RandomNumberGenerator.GetBytes(32);
        byte[] prepared = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, 128);
        byte[] verifier = Group.Verifier([], prepared, salt);
        CryptographicOperations.ZeroMemory(prepared);
        byte[] secret = RandomNumberGenerator.GetBytes(64);
        try
        {
            await s.WriteAsync(Challenge(salt, Group.ServerPublic(verifier, secret), iterations), ct);
            var (a, m1) = Packet2(await ReadPacket(s, ct));
            var result = Group.Server([], salt, verifier, secret, a);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(result.M1, m1))
                {
                    await Reject(s, ct);
                    throw new AuthenticationException("Client proof M1 mismatch (wrong password).");
                }
                await s.WriteAsync(FinalProof(result.M2), ct);
                await s.WriteAsync(new byte[4], ct); // SecurityResult = 0
                return SHA256.HashData(result.Key)[..16];
            }
            finally
            {
                CryptographicOperations.ZeroMemory(result.Key);
                CryptographicOperations.ZeroMemory(result.SharedSecret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(verifier);
        }
    }

    internal static async Task<byte[]> Read(Stream s, int count, CancellationToken ct)
    {
        byte[] data = new byte[count];
        await s.ReadExactlyAsync(data, ct);
        return data;
    }

    private static async Task<byte[]> ReadPacket(Stream s, CancellationToken ct) =>
        await Read(s, Wire.Size(Wire.U32(await Read(s, 4, ct)), 65545, "RSA1 packet"), ct);

    /// <summary>RSA1 envelope (§4.2.4.2): u16 version, "RSA1", u16 authtype, u16 length, body.</summary>
    private static int Authtype(byte[] packet)
    {
        if (packet.Length < 10 || !packet.AsSpan(2, 4).SequenceEqual("RSA1"u8))
            throw new InvalidDataException("Expected an RSA1 envelope.");
        return Wire.U16(packet, 6);
    }

    private static ReadOnlySpan<byte> Body(byte[] packet, int authtype)
    {
        if (Authtype(packet) != authtype) throw new InvalidDataException($"Expected RSA1 authtype {authtype}.");
        int length = Wire.U16(packet, 8);
        if (10 + length > packet.Length) throw new InvalidDataException("Truncated RSA1 body.");
        return packet.AsSpan(10, length);
    }

    /// <summary>Response to authtype 0 (§4.2.4.1): u32_be(n+7) || u32_le 0x100 || u16_be n || DER || 00.</summary>
    internal static byte[] KeyResponse(RSA rsa)
    {
        byte[] der = rsa.ExportSubjectPublicKeyInfo();
        byte[] message = new byte[4 + der.Length + 7];
        Wire.Put32(message, 0, (uint)(der.Length + 7));
        message[5] = 1; // little-endian 0x100
        Wire.Put16(message, 8, der.Length);
        der.CopyTo(message, 10);
        return message;
    }

    private string Identity(byte[] packet)
    {
        byte[] plain;
        try { plain = rsa.Decrypt(Body(packet, 2)[..256], RSAEncryptionPadding.Pkcs1); }
        catch (CryptographicException e)
        {
            throw new CryptographicException("Could not decrypt RSA1 packet-1. The client may have encrypted it to a " +
                "cached server key without asking for this relay's key; connect on a port it has not seen.", e);
        }
        var f = new Fields(plain);
        if (f.Dword() != plain.Length - 4) throw new InvalidDataException("Invalid packet-1 identity length.");
        return Encoding.UTF8.GetString(f.Take((int)f.Dword()));
    }

    /// <summary>Server packets nest as four marker bytes, u16 (length − 6), u32 (length − 10), payload.</summary>
    private static byte[] Nested(byte[] payload)
    {
        byte[] message = new byte[14 + payload.Length];
        Wire.Put32(message, 0, (uint)(message.Length - 4));
        Wire.Put32(message, 4, 2);
        Wire.Put16(message, 8, message.Length - 10);
        Wire.Put32(message, 10, (uint)payload.Length);
        payload.CopyTo(message, 14);
        return message;
    }

    internal static byte[] Challenge(byte[] salt, byte[] serverPublic, int iterations)
    {
        byte[] options = Encoding.UTF8.GetBytes(Options);
        var n = Type33.AppleModulus;
        byte[] inner = new byte[1 + 2 + n.Length + 2 + 1 + 1 + salt.Length + 2 + serverPublic.Length + 8 + 2 + options.Length];
        int p = 1;
        Wire.Put16(inner, p, n.Length); n.CopyTo(inner, p + 2); p += 2 + n.Length;
        Wire.Put16(inner, p, 1); inner[p + 2] = 5; p += 3;
        inner[p] = (byte)salt.Length; salt.CopyTo(inner, p + 1); p += 1 + salt.Length;
        Wire.Put16(inner, p, serverPublic.Length); serverPublic.CopyTo(inner, p + 2); p += 2 + serverPublic.Length;
        Wire.Put32(inner, p + 4, (uint)iterations); p += 8;
        Wire.Put16(inner, p, options.Length); options.CopyTo(inner, p + 2);
        return Nested(inner);
    }

    /// <summary>Packet-2 body (§4.2.4.5): u16 0, u16 inner_len, %m A, %o M1, %s options, %o client_random.</summary>
    private static (byte[] A, byte[] M1) Packet2(byte[] packet)
    {
        var body = Body(packet, 2);
        if (body.Length < 4) throw new InvalidDataException("Truncated packet-2.");
        int length = Wire.U16(body, 2);
        if (4 + length > body.Length) throw new InvalidDataException("Truncated packet-2 inner fields.");
        var f = new Fields(body.Slice(4, length));
        var a = f.Medium();
        var m1 = f.Opaque();
        if (f.Text() != Options) throw new InvalidDataException("Packet-2 did not echo the SRP options.");
        f.Opaque();
        f.End();
        return (a, m1);
    }

    internal static byte[] FinalProof(byte[] m2)
    {
        byte[] inner = new byte[1 + m2.Length + 1 + 16 + 2 + 4];
        inner[0] = (byte)m2.Length;
        m2.CopyTo(inner, 1);
        inner[1 + m2.Length] = 16;
        RandomNumberGenerator.Fill(inner.AsSpan(2 + m2.Length, 16));
        return Nested(inner);
    }

    /// <summary>macOS answers a wrong user or password with an empty final proof (see Type33.Verify).</summary>
    private static async Task Reject(Stream s, CancellationToken ct) => await s.WriteAsync(new byte[] { 0, 0, 0, 2, 0, 0 }, ct);
}
