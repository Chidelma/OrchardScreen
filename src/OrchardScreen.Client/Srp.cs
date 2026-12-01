using System.Numerics;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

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
        var x = Exponent(identity, password, salt);
        var u = Integer(Hash(aPublic, paddedB));
        if (u == 0) throw new InvalidDataException("Invalid SRP scrambling parameter.");
        var basis = ((bPublic - Multiplier() * BigInteger.ModPow(g, x, n)) % n + n) % n;
        if (basis == 0) throw new InvalidDataException("Invalid SRP shared secret.");
        return Finish(identity, salt, aPublic, paddedB, Pad(BigInteger.ModPow(basis, a + u * x, n)));
    }

    /// <summary>The verifier v = g^x a server stores for a password.</summary>
    internal byte[] Verifier(byte[] identity, byte[] password, byte[] salt) =>
        Pad(BigInteger.ModPow(Integer(generator), Exponent(identity, password, salt), Integer(modulus)));

    /// <summary>Server public value B = k·v + g^b.</summary>
    internal byte[] ServerPublic(byte[] verifier, byte[] secret)
    {
        var n = Integer(modulus);
        if (Integer(secret) == 0) throw new InvalidDataException("Invalid SRP exponent.");
        return Pad((Multiplier() * Integer(verifier) + BigInteger.ModPow(Integer(generator), Integer(secret), n)) % n);
    }

    /// <summary>Server side of Compute: the session key and the M1 the client must have sent.</summary>
    internal Result Server(byte[] identity, byte[] salt, byte[] verifier, byte[] secret, byte[] clientPublic)
    {
        var n = Integer(modulus);
        var aPublic = Integer(clientPublic);
        if (aPublic % n == 0) throw new InvalidDataException("Invalid SRP client public value.");
        var paddedA = Pad(aPublic);
        var paddedB = ServerPublic(verifier, secret);
        var u = Integer(Hash(paddedA, paddedB));
        if (u == 0) throw new InvalidDataException("Invalid SRP scrambling parameter.");
        var basis = aPublic * BigInteger.ModPow(Integer(verifier), u, n) % n;
        return Finish(identity, salt, paddedA, paddedB, Pad(BigInteger.ModPow(basis, Integer(secret), n)));
    }

    private BigInteger Multiplier() => Integer(Hash(modulus, Pad(Integer(generator))));

    private BigInteger Exponent(byte[] identity, byte[] password, byte[] salt) =>
        Integer(Hash(salt, Hash(identity, [(byte)':'], password)));

    private Result Finish(byte[] identity, byte[] salt, byte[] aPublic, byte[] paddedB, byte[] shared)
    {
        var key = Hash(shared);
        // M1 hashes g padded to the modulus length (corecrypto style). Unpadded H(g)
        // makes macOS reject packet-2 with an empty final proof; verified live.
        byte[] groupHash = Hash(modulus), generatorHash = Hash(Pad(Integer(generator)));
        for (int i = 0; i < groupHash.Length; i++) groupHash[i] ^= generatorHash[i];
        var m1 = Hash(groupHash, Hash(identity), salt, aPublic, paddedB, key);
        return new(aPublic, shared, key, m1, Hash(aPublic, m1, key));
    }
}
