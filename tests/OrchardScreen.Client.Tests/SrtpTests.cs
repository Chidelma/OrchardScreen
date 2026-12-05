using System.Buffers.Binary;
using System.Security.Cryptography;

namespace OrchardScreen.Client.Tests;

public class SrtpTests
{
    private static readonly byte[] MasterKey = Convert.FromHexString("f0f04914b513f2763a1b1fa130f10e2998f6f6e43e4309d1e622a0e332b9f1b6");
    private static readonly byte[] MasterSalt = Convert.FromHexString("3b04803de51ee7c96423ab5b78d2");

    [Theory]
    [InlineData(0x0000_ffffUL, (ushort)0x0000, 1u)]
    [InlineData(0x0001_0000UL, (ushort)0xffff, 0u)]
    [InlineData(0x0000_0000UL, (ushort)0xffff, 0u)]
    public void EstimatesRolloverAcrossSequenceBoundary(ulong highest, ushort sequence, uint roc) =>
        Assert.Equal(roc, RtpSequence.EstimateRoc(highest, sequence));

    [Fact]
    public void Rfc6188Section72KeyDerivation()
    {
        Assert.Equal(Convert.FromHexString("5ba1064e30ec51613cad926c5a28ef731ec7fb397f70a960653caf06554cd8c4"),
            SrtpReceiver.Derive(MasterKey, MasterSalt, 0, 32));
        Assert.Equal(Convert.FromHexString("fd9c32d39ed5fbb5a9dc96b30818454d1313dc05"), SrtpReceiver.Derive(MasterKey, MasterSalt, 1, 20));
        Assert.Equal(Convert.FromHexString("fa31791685ca444a9e07c6c64e93"), SrtpReceiver.Derive(MasterKey, MasterSalt, 2, 14));
    }

    [Fact]
    public void Rfc6188Section71Keystream()
    {
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("57f82fe3613fd170a85ec93c40b1f0922ec4cb0dc025b58272147cc438944a98");
        var data = new byte[48];
        SrtpReceiver.Keystream(aes, Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9fafbfcfd0000"), data);
        Assert.Equal(Convert.FromHexString("92bdd28a93c3f52511c677d08b5515a49da71b2378a854f67050756ded165bac63c4868b7096d88421b563b8c94c9a31"), data);
    }

    [Fact]
    public void SessionEncryptsAlternatingPacketSizesThroughTheLastByte()
    {
        using var session = new SrtpReceiver.Session(MasterKey, MasterSalt, 0);
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("5ba1064e30ec51613cad926c5a28ef731ec7fb397f70a960653caf06554cd8c4");
        byte[] salt = Convert.FromHexString("fa31791685ca444a9e07c6c64e93");
        var random = new Random(17);
        ulong index = 0x10002;
        const uint source = 0x12345678;
        foreach (int size in new[] { 1200, 1, 65501, 16, 0, 17, 1199 })
        {
            var payload = new byte[size];
            random.NextBytes(payload);
            byte[] counters = new byte[(size + 15) / 16 * 16];
            for (int b = 0; b < counters.Length / 16; b++)
            {
                var block = counters.AsSpan(b * 16, 16);
                BinaryPrimitives.WriteUInt32BigEndian(block[4..], source);
                BinaryPrimitives.WriteUInt64BigEndian(block[8..], index << 16 | (uint)b);
                for (int i = 0; i < salt.Length; i++) block[i] ^= salt[i];
            }
            var stream = aes.EncryptEcb(counters, PaddingMode.None);
            var expected = payload.Select((value, i) => (byte)(value ^ stream[i])).ToArray();
            session.Crypt(payload, source, index++);
            Assert.Equal(expected, payload);
        }
    }

    [Fact]
    public void RtpRoundTripsAcrossSequenceWrap()
    {
        byte[] blob = [.. MasterKey, .. MasterSalt];
        using var receiver = new SrtpReceiver(blob);
        foreach (var (seq, roc) in new (ushort, uint)[] { (0xfffe, 0), (0xffff, 0), (0x0000, 1), (0xfffd, 0), (0x0001, 1) })
        {
            byte[] payload = [0x40, 0x01, (byte)seq, 0xaa, 0xbb];
            var packet = Protect(seq, roc, 0x1234_5678, payload);
            var plain = receiver.UnprotectRtp(packet, out bool authenticated, out ulong index);
            Assert.True(authenticated);
            Assert.Equal(((ulong)roc << 16) | seq, index);
            Assert.Equal(payload, plain[12..].ToArray());
        }
    }

    [Fact]
    public void RtpWithAlteredTagIsRejected()
    {
        using var receiver = new SrtpReceiver([.. MasterKey, .. MasterSalt]);
        var packet = Protect(7, 0, 1, [1, 2, 3]);
        packet[^1] ^= 1;
        var original = packet.ToArray();
        Assert.True(receiver.UnprotectRtp(packet, out bool authenticated, out _).IsEmpty);
        Assert.False(authenticated);
        Assert.Equal(original, packet);
    }

    [Fact]
    public void FirstPacketMayFollowAnUnseenWrap()
    {
        using var receiver = new SrtpReceiver([.. MasterKey, .. MasterSalt]);
        Assert.False(receiver.UnprotectRtp(Protect(0, 1, 9, [1]), out _, out _).IsEmpty);
        Assert.False(receiver.UnprotectRtp(Protect(1, 1, 9, [2]), out _, out _).IsEmpty);
    }

    [Fact]
    public void RepeatedRtpIsDroppedAndLateRtpInWindowIsKept()
    {
        using var receiver = new SrtpReceiver([.. MasterKey, .. MasterSalt]);
        var late = Protect(8, 0, 3, [8]);
        var replay = late.ToArray();
        Assert.False(receiver.UnprotectRtp(Protect(10, 0, 3, [10]), out _, out _).IsEmpty);
        Assert.False(receiver.UnprotectRtp(late, out _, out _).IsEmpty);
        Assert.True(receiver.UnprotectRtp(replay, out bool authenticated, out ulong index).IsEmpty);
        Assert.True(authenticated);
        Assert.Equal(8UL, index);
        Assert.True(receiver.UnprotectRtp(Protect(10, 0, 3, [10]), out _, out _).IsEmpty);
        Assert.False(receiver.UnprotectRtp(Protect(100, 0, 3, [100]), out _, out _).IsEmpty);
        Assert.True(receiver.UnprotectRtp(Protect(20, 0, 3, [20]), out _, out _).IsEmpty);
    }

    [Fact]
    public void ReplayWindowAcceptsAge63AndRejectsAge64()
    {
        using var receiver = new SrtpReceiver([.. MasterKey, .. MasterSalt]);
        Assert.False(receiver.UnprotectRtp(Protect(100, 0, 3, [1]), out _, out _).IsEmpty);
        Assert.False(receiver.UnprotectRtp(Protect(37, 0, 3, [2]), out _, out _).IsEmpty);
        Assert.True(receiver.UnprotectRtp(Protect(36, 0, 3, [3]), out bool authenticated, out ulong index).IsEmpty);
        Assert.True(authenticated);
        Assert.Equal(36UL, index);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RtcpRoundTrips(bool encrypted)
    {
        using var receiver = new SrtpReceiver([.. MasterKey, .. MasterSalt]);
        byte[] report = [0x80, 200, 0, 6, 0xca, 0xfe, 0xba, 0xbe, .. Enumerable.Range(0, 21).Select(i => (byte)i)];
        uint index = 0x1234 | (encrypted ? 0x8000_0000 : 0);
        var packet = report.ToArray();
        if (encrypted)
        {
            var iv = new byte[16];
            SrtpReceiver.Derive(MasterKey, MasterSalt, 5, 14).CopyTo(iv, 0);
            for (int i = 0; i < 4; i++) iv[4 + i] ^= report[4 + i];
            iv[12] ^= 0x12;
            iv[13] ^= 0x34;
            using var aes = Aes.Create();
            aes.Key = SrtpReceiver.Derive(MasterKey, MasterSalt, 3, 32);
            SrtpReceiver.Keystream(aes, iv, packet.AsSpan(8));
        }
        var word = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, index);
        byte[] authenticated = [.. packet, .. word];
        var tag = HMACSHA1.HashData(SrtpReceiver.Derive(MasterKey, MasterSalt, 4, 20), authenticated);
        Assert.Equal(report, receiver.UnprotectRtcp([.. authenticated, .. tag[..10]]));
    }

    private static byte[] Protect(ushort seq, uint roc, uint ssrc, byte[] payload) =>
        SrtpSender.Protect([.. MasterKey, .. MasterSalt], seq, roc, ssrc, payload);
}
