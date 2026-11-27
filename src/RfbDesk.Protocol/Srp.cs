using System.Numerics;
using System.Security.Cryptography;

namespace RfbDesk.Protocol;

internal sealed class Srp(byte[] modulus, byte[] generator, HashAlgorithmName hash)
{
    internal sealed record Result(byte[] A, byte[] SharedSecret, byte[] Key, byte[] M1, byte[] M2);
    private static BigInteger Integer(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private byte[] Pad(BigInteger value)
    {
        byte[] result = new byte[modulus.Length];
        value.TryWriteBytes(result.AsSpan(result.Length - value.GetByteCount(isUnsigned: true)), out _, true, true);
        return result;
    }

    private byte[] Hash(params byte[][] values)
    {
        using var digest = IncrementalHash.CreateHash(hash);
        foreach (var value in values) digest.AppendData(value);
        return digest.GetHashAndReset();
    }

    internal Result Compute(byte[] identity, byte[] password, byte[] salt, byte[] serverPublic, byte[] secret)
    {
        var n = Integer(modulus);
        var g = Integer(generator);
        var bPublic = Integer(serverPublic);
        var a = Integer(secret);
        if (bPublic <= 0 || bPublic >= n || a == 0)
            throw new InvalidDataException("Invalid SRP public value or exponent.");
        var aPublic = Pad(BigInteger.ModPow(g, a, n));
        var paddedB = Pad(bPublic);
        var k = Integer(Hash(modulus, Pad(g)));
        var x = Integer(Hash(salt, Hash(identity, [(byte)':'], password)));
        var u = Integer(Hash(aPublic, paddedB));
        if (u == 0) throw new InvalidDataException("Invalid SRP scrambling parameter.");
        var basis = ((bPublic - k * BigInteger.ModPow(g, x, n)) % n + n) % n;
        if (basis == 0) throw new InvalidDataException("Invalid SRP shared secret.");
        var shared = Pad(BigInteger.ModPow(basis, a + u * x, n));
        var key = Hash(shared);
        // M1 hashes g padded to the modulus length (corecrypto style). Unpadded H(g)
        // makes macOS reject packet-2 with an empty final proof; verified live.
        byte[] groupHash = Hash(modulus), generatorHash = Hash(Pad(g));
        for (int i = 0; i < groupHash.Length; i++) groupHash[i] ^= generatorHash[i];
        var m1 = Hash(groupHash, Hash(identity), salt, aPublic, paddedB, key);
        return new(aPublic, shared, key, m1, Hash(aPublic, m1, key));
    }
}
