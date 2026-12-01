using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OrchardScreen.Client;

internal static class Type33
{
    internal sealed record Challenge(byte[] N, byte[] G, byte[] Salt, byte[] B, int Iterations, string Options);

    internal static byte[] Envelope(int type, byte[] body, int tail = 0)
    {
        byte[] message = new byte[14 + body.Length + tail];
        Wire.Put32(message, 0, (uint)(message.Length - 4));
        Wire.Put16(message, 4, 0x0100);
        "RSA1"u8.CopyTo(message.AsSpan(6));
        Wire.Put16(message, 10, type);
        Wire.Put16(message, 12, body.Length);
        body.CopyTo(message, 14);
        return message;
    }

    // Verified on the local Mac as one write, including the security selector.
    internal static byte[] SelectAndRequestKey() => [33, .. Envelope(0, [])];

    private static async Task<byte[]> ReadPacket(Transport io, string name, CancellationToken ct)
    {
        long start = io.Received;
        try
        {
            int size = Wire.Size(Wire.U32(await io.Bytes(4, ct)), 65545, name);
            if (size <= 1) throw new InvalidDataException($"{name}: server returned status {size}.");
            byte[] data = await io.Bytes(size, ct);
            io.TraceRead(name, start);
            return data;
        }
        catch (EndOfStreamException error)
        {
            throw new EndOfStreamException($"Server closed while reading {name}.", error);
        }
    }

    internal static void ImportPublicKey(RSA rsa, byte[] response)
    {
        // The key-response marker alone is a little-endian/host-order u32.
        if (response.Length < 7 || BinaryPrimitives.ReadUInt32LittleEndian(response) != 0x100)
            throw new InvalidDataException("Invalid RSA public-key response.");
        int n = Wire.U16(response, 4);
        if (response.Length != n + 7 || response[^1] != 0)
            throw new InvalidDataException("Invalid RSA public-key response length.");
        rsa.ImportSubjectPublicKeyInfo(response.AsSpan(6, n), out int consumed);
        if (consumed != n || rsa.KeySize != 2048)
            throw new InvalidDataException("Expected a 2048-bit RSA SubjectPublicKeyInfo.");
    }

    internal static byte[] Identity(string username, RSA rsa)
    {
        byte[] name = Encoding.UTF8.GetBytes(username);
        byte[] plain = new byte[11 + name.Length];
        Wire.Put32(plain, 0, (uint)(plain.Length - 4));
        Wire.Put32(plain, 4, (uint)name.Length);
        name.CopyTo(plain, 8);
        return Envelope(2, rsa.Encrypt(plain, RSAEncryptionPadding.Pkcs1), 384);
    }

    internal static ReadOnlySpan<byte> Inner(byte[] packet)
    {
        // Live challenge: four marker bytes, BE u16 nested size, BE u32 payload size.
        // The final-proof layout follows the challenge (§4.2.4.7).
        if (packet.Length >= 10 && Wire.U16(packet, 4) == packet.Length - 6 &&
            Wire.U32(packet, 6) == packet.Length - 10) return packet.AsSpan(10);
        // §4.2.4.4 also describes a one-byte step followed by two BE u32 sizes.
        if (packet.Length >= 9 && Wire.U32(packet, 1) == packet.Length - 5 &&
            Wire.U32(packet, 5) == packet.Length - 9) return packet.AsSpan(9);
        throw new InvalidDataException(
            $"Invalid type-33 nested packet lengths ({packet.Length} bytes: {Convert.ToHexString(packet.AsSpan(0, Math.Min(packet.Length, 32)))}).");
    }

    internal static Challenge ParseChallenge(byte[] packet)
    {
        var f = new Fields(Inner(packet));
        if (f.Byte() != 0) throw new InvalidDataException("SRP challenge rejected.");
        var n = f.Medium();
        var g = f.Medium();
        var salt = f.Opaque();
        var b = f.Medium();
        ulong iterations = f.Qword();
        var options = f.Text();
        f.End();
        if (!n.AsSpan().SequenceEqual(AppleModulus) || !g.AsSpan().SequenceEqual(new byte[] { 5 }) ||
            salt.Length != 32 || b.Length != n.Length || iterations is 0 or > int.MaxValue ||
            !options.Split(',').Contains("mda=SHA-512") || !options.Split(',').Contains("kdf=SALTED-SHA512-PBKDF2"))
            throw new InvalidDataException("Unsupported SRP challenge group, hash, KDF or field length.");
        return new(n, g, salt, b, (int)iterations, options);
    }

    internal static byte[] Packet2(Srp.Result proof, string options)
    {
        byte[] echo = Encoding.UTF8.GetBytes(options);
        int length = 2 + proof.A.Length + 1 + proof.M1.Length + 2 + echo.Length + 1 + 16;
        byte[] body = new byte[4 + length];
        Wire.Put16(body, 2, length);
        Wire.Put16(body, 4, proof.A.Length);
        proof.A.CopyTo(body, 6);
        int p = 6 + proof.A.Length;
        body[p++] = checked((byte)proof.M1.Length);
        proof.M1.CopyTo(body, p);
        p += proof.M1.Length;
        Wire.Put16(body, p, echo.Length);
        echo.CopyTo(body, p + 2);
        p += 2 + echo.Length;
        body[p++] = 16;
        RandomNumberGenerator.Fill(body.AsSpan(p));
        return Envelope(2, body, 384);
    }

    internal static void Verify(byte[] packet, byte[] expected)
    {
        // macOS answers a wrong user name or password with an empty final proof.
        if (packet.Length == 2 && packet[0] == 0 && packet[1] == 0)
            throw new System.Security.Authentication.AuthenticationException("The Mac rejected the user name or password.");
        var f = new Fields(Inner(packet));
        var m2 = f.Opaque();
        if (!CryptographicOperations.FixedTimeEquals(m2, expected))
            throw new InvalidDataException("Type-33 server proof M2 mismatch.");
        if (f.Opaque().Length != 16 || f.Word() != 0 || f.Dword() != 0)
            throw new InvalidDataException("Malformed type-33 final proof.");
        f.End();
    }

    internal static async Task<byte[]> Authenticate(Transport io, string user,
        Func<CancellationToken, ValueTask<string?>> getPassword, Action<string> log, CancellationToken ct)
    {
        await io.Send("select type 33 + RSA1 public-key request", SelectAndRequestKey(), ct);
        var keyResponse = await ReadPacket(io, "RSA1 public key", ct);
        using var rsa = RSA.Create();
        ImportPublicKey(rsa, keyResponse);
        log($"RSA public key DER={Wire.U16(keyResponse, 4)} bytes, RSA-{rsa.KeySize}");
        await io.Send("RSA1 packet-1", Identity(user, rsa), ct);
        var challenge = ParseChallenge(await ReadPacket(io, "SRP challenge", ct));
        log($"SRP challenge N={challenge.N.Length} bytes g=5 salt={challenge.Salt.Length} bytes B={challenge.B.Length} bytes iterations={challenge.Iterations} options={challenge.Options}");
        string? password = await getPassword(ct);
        if (password == null) throw new OperationCanceledException("Stopped after SRP challenge, before packet-2.");
        var prepared = Rfc2898DeriveBytes.Pbkdf2(password, challenge.Salt, challenge.Iterations, HashAlgorithmName.SHA512, 128);
        byte[] exponent = RandomNumberGenerator.GetBytes(64);
        Srp.Result proof;
        try
        {
            proof = new Srp(challenge.N, challenge.G, HashAlgorithmName.SHA512)
                .Compute([], prepared, challenge.Salt, challenge.B, exponent);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prepared);
            CryptographicOperations.ZeroMemory(exponent);
        }
        try
        {
            await io.Send("RSA1 packet-2", Packet2(proof, challenge.Options), ct);
            Verify(await ReadPacket(io, "SRP final proof", ct), proof.M2);
            log("SRP server proof M2 verified");
            long start = io.Received;
            uint result = Wire.U32(await io.Bytes(4, ct));
            io.TraceRead("SecurityResult", start);
            if (result != 0) throw new InvalidDataException($"Type-33 SecurityResult={result}.");
            log("Type-33 authentication succeeded (SecurityResult=0)");
            return SHA256.HashData(proof.Key)[..16];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(proof.Key);
            CryptographicOperations.ZeroMemory(proof.SharedSecret);
        }
    }

    // RFC 5054 Appendix A, 4096-bit group.
    internal static readonly byte[] AppleModulus = Convert.FromHexString(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E08" +
        "8A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B" +
        "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9" +
        "A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6" +
        "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8" +
        "FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
        "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C" +
        "180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
        "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D" +
        "04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D" +
        "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D226" +
        "1AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFC" +
        "E0FD108E4B82D120A92108011A723C12A787E6D788719A10BDBA5B26" +
        "99C327186AF4E23C1A946834B6150BDA2583E9CA2AD44CE8DBBBC2DB" +
        "04DE8EF92E8EFC141FBECAA6287C59474E6BC05D99B2964FA090C3A2" +
        "233BA186515BE7ED1F612970CEE2D7AFB81BDD762170481CD0069127" +
        "D5B05AA993B4EA988D8FDDC186FFB7DC90A6C08F4DF435C934063199" +
        "FFFFFFFFFFFFFFFF");
}
