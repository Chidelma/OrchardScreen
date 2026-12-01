using System.Security.Cryptography;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class RecordTests
{
    private static readonly byte[] Wrap = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
    private static readonly byte[] Key = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
    private static readonly byte[] Rekey = Convert.FromHexString(
        "0000001169C4E0D86A7B0430D8CDB78070B4C55A" + "C6A13B37878F5B826F4F8162A1C8D879");

    [Fact]
    public void RecordsChainInEachDirectionAndUnwrapKnownKeyAndIv()
    {
        using var a = new RecordLayer(Wrap);
        using var b = new RecordLayer(Wrap);
        Assert.Equal(17u, a.Install(Rekey));
        b.Install(Rekey);
        using var aes = Aes.Create();
        aes.Key = Key;
        aes.Padding = PaddingMode.None;
        using var independent = aes.CreateDecryptor(Key, new byte[16]);
        for (uint seq = 0; seq < 3; seq++)
        {
            byte[] payload = [0x11, (byte)seq];
            var packet = a.Encrypt(payload);
            int size = Wire.U16(packet);
            var plain = new byte[size];
            independent.TransformBlock(packet, 2, size, plain, 0);
            Assert.Equal(payload, plain.AsSpan(2, Wire.U16(plain)).ToArray());
            byte[] signed = new byte[4 + size - 20];
            Wire.Put32(signed, 0, seq);
            plain.AsSpan(0, size - 20).CopyTo(signed.AsSpan(4));
            Assert.Equal(SHA1.HashData(signed), plain[^20..]);
            Assert.Equal(payload, b.Decrypt(packet.AsSpan(2)));
        }
        // First outbound record from b still has sequence 0 and the original IV.
        Assert.Equal(new byte[] { 7 }, a.Decrypt(b.Encrypt([7]).AsSpan(2)));
    }

    [Fact]
    public void RekeyRotatesWrapKeyAndPreservesSequences()
    {
        using var writer = new RecordLayer(Wrap);
        writer.Install(Rekey);
        writer.Encrypt([1]);
        using var aes = Aes.Create();
        aes.Key = Key;
        byte[] newKey = Enumerable.Repeat((byte)0x42, 16).ToArray();
        byte[] iv = Enumerable.Repeat((byte)0x24, 16).ToArray();
        writer.Install([0,0,0,9, .. aes.EncryptEcb([.. newKey, .. iv], PaddingMode.None)]);
        var packet = writer.Encrypt([2]);
        aes.Key = newKey;
        var plain = aes.DecryptCbc(packet.AsSpan(2), iv, PaddingMode.None);
        Assert.Equal(SHA1.HashData(new byte[] { 0,0,0,1 }.Concat(plain[..^20]).ToArray()), plain[^20..]);
    }

    [Fact]
    public void AnySingleByteCiphertextChangeFailsIntegrity()
    {
        using var writer = new RecordLayer(Wrap);
        writer.Install(Rekey);
        var body = writer.Encrypt(new byte[73])[2..];
        for (int i = 0; i < body.Length; i++)
        {
            using var reader = new RecordLayer(Wrap);
            reader.Install(Rekey);
            var damaged = (byte[])body.Clone();
            damaged[i] ^= 0x01;
            Assert.Contains("integrity", Assert.Throws<InvalidDataException>(() => reader.Decrypt(damaged)).Message);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(33)]
    [InlineData(65535)]
    public void InvalidCiphertextLengthsFailBeforeReadingBody(int length)
    {
        Assert.Throws<InvalidDataException>(() => RecordLayer.ValidateLength(length));
    }

    [Fact]
    public async Task PayloadCanCrossUnequalRecordAndReadBoundaries()
    {
        using var sender = new RecordLayer(Wrap);
        using var receiver = new RecordLayer(Wrap);
        sender.Install(Rekey);
        receiver.Install(Rekey);
        using var stream = new MemoryStream([.. sender.Encrypt([1]), .. sender.Encrypt([2,3,4]), .. sender.Encrypt([5,6])]);
        var io = new Transport(stream, null) { Records = receiver };
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(new byte[] { 1, 2 }, await io.Bytes(2, ct));
        Assert.Equal(new byte[] { 3, 4, 5, 6 }, await io.Bytes(4, ct));
    }

    [Fact]
    public async Task BufferedTransportTransitionsFromCleartextToEncryptedAndWritesPairsContiguously()
    {
        using var sender = new RecordLayer(Wrap);
        using var receiver = new RecordLayer(Wrap);
        sender.Install(Rekey);
        // Server writes cleartext prelude bytes immediately followed by encrypted records in one stream.
        byte[] cleartext = [0xaa, 0xbb, 0xcc, 0xdd];
        byte[] large = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 31)).ToArray();
        var wire = new MemoryStream();
        wire.Write(cleartext);
        for (int offset = 0; offset < large.Length; offset += RecordLayer.MaxBody)
        {
            int n = Math.Min(RecordLayer.MaxBody, large.Length - offset);
            wire.Write(sender.Encrypt(large.AsSpan(offset, n)));
        }
        wire.Position = 0;

        using var io = new Transport(wire, null) { Records = receiver };
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(cleartext, await io.Bytes(cleartext.Length, ct));
        await io.InstallRekey(Rekey, ct);
        Assert.Equal(large, await io.Bytes(large.Length, ct));

        using var outStream = new MemoryStream();
        using var tx = new RecordLayer(Wrap);
        using var rx = new RecordLayer(Wrap);
        tx.Install(Rekey);
        rx.Install(Rekey);
        using var outIo = new Transport(outStream, null) { Records = tx };
        await outIo.Send("first", [5, 8, 0, 1, 0, 2], ct, ("second", [5, 0, 0, 1, 0, 2]));
        var written = outStream.ToArray();
        int len1 = Wire.U16(written, 0);
        int len2 = Wire.U16(written, 2 + len1);
        Assert.Equal(2 + len1 + 2 + len2, written.Length);
        Assert.Equal(new byte[] { 5, 8, 0, 1, 0, 2 }, rx.Decrypt(written.AsSpan(2, len1)));
        Assert.Equal(new byte[] { 5, 0, 0, 1, 0, 2 }, rx.Decrypt(written.AsSpan(4 + len1, len2)));
    }
}
