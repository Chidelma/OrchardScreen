using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using OrchardScreen.Cli;

namespace OrchardScreen.Client.Tests;

public sealed class RelayTests
{
    private const string User = "alice", Password = "correct horse";
    private const int Iterations = 1000;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(TcpClient Client, TcpClient Server)> Pair()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        var accept = listener.AcceptTcpClientAsync(Ct).AsTask();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, Ct);
        var server = await accept;
        listener.Stop();
        return (client, server);
    }

    /// <summary>The client half of RfbSession's handshake: banner, security types, type 33.</summary>
    private static async Task<byte[]> SignIn(Transport io, string password)
    {
        Assert.Equal(Messages.Banner, await io.Bytes(12, Ct));
        await io.Send("ProtocolVersion", Messages.Banner, Ct);
        Assert.Contains((byte)33, await io.Bytes((await io.Bytes(1, Ct))[0], Ct));
        return await Type33.Authenticate(io, User, _ => ValueTask.FromResult<string?>(password), _ => { }, Ct);
    }

    [Fact]
    public async Task ServerAuthenticationMatchesTheClient()
    {
        var (client, server) = await Pair();
        using var c = client;
        using var s = server;
        using var rsa = RSA.Create(2048);
        var accept = new Type33Server(User, Password, rsa, Iterations).Accept(s.GetStream(), Ct);
        byte[] clientWrap = await SignIn(new Transport(c.GetStream(), null), Password);
        Assert.Equal(clientWrap, await accept);
        Assert.Equal(16, clientWrap.Length);
    }

    [Fact]
    public async Task ServerRejectsAWrongPasswordTheWayTheMacDoes()
    {
        var (client, server) = await Pair();
        using var c = client;
        using var s = server;
        using var rsa = RSA.Create(2048);
        var accept = new Type33Server(User, Password, rsa, Iterations).Accept(s.GetStream(), Ct);
        await Assert.ThrowsAsync<AuthenticationException>(() => SignIn(new Transport(c.GetStream(), null), "wrong"));
        await Assert.ThrowsAsync<AuthenticationException>(() => accept);
    }

    [Fact]
    public void RekeyBodyInstallsUnderTheSameWrapKey()
    {
        byte[] wrap = RandomNumberGenerator.GetBytes(16);
        byte[] body = Relay.RekeyBody(wrap);
        Wire.Put32(body, 0, 7);
        using var a = new RecordLayer(wrap);
        using var b = new RecordLayer(wrap);
        Assert.Equal(7u, a.Install(body));
        Assert.Equal(7u, b.Install(body));
        byte[] message = [1, 2, 3, 4, 5];
        Assert.Equal(message, b.Decrypt(a.Encrypt(message).AsSpan(2)));
        Assert.Equal(message, a.Decrypt(b.Encrypt(message).AsSpan(2)));
    }

    /// <summary>A minimal offer (§10.3) with distinct random key blobs: audio at +0x24/+0x52, video1 after
    /// the 4-byte audio offer. The header follows the native offer captured on 2026-11-29:
    /// `1c 00`, u16 size of the rest, u16 version 3.</summary>
    private static (byte[] Offer, byte[][] Keys) Offer()
    {
        byte[] offer = new byte[0x80 + 4 + 2 * Capture.KeyLength + 4];
        offer[0] = 0x1c;
        Wire.Put16(offer, 2, offer.Length - 4);
        Wire.Put16(offer, 4, 3);
        Wire.Put16(offer, 0x0a, 4);
        Wire.Put16(offer, 0x0c, 4);
        int[] at = [0x24, 0x52, 0x84, 0x84 + Capture.KeyLength];
        var keys = at.Select(_ => RandomNumberGenerator.GetBytes(Capture.KeyLength)).ToArray();
        for (int i = 0; i < at.Length; i++) keys[i].CopyTo(offer, at[i]);
        return (offer, keys);
    }

    [Fact]
    public async Task RelayForwardsBothDirectionsAndRedactsOfferKeys()
    {
        var (offer, keys) = Offer();
        byte[] reply = [0x1c, 0x00, .. keys[1], 0xaa];
        using var macRsa = RSA.Create(2048);
        var mac = new TcpListener(IPAddress.Loopback, 0);
        mac.Start();
        byte[]? offerAtMac = null;
        async Task FakeMac()
        {
            using var c = await mac.AcceptTcpClientAsync(Ct);
            var s = c.GetStream();
            byte[] wrap = await new Type33Server(User, Password, macRsa, Iterations).Accept(s, Ct);
            Assert.Equal([0xc1], await Type33Server.Read(s, 1, Ct));
            await s.WriteAsync((byte[])[0x07, 0x80, 0x04, 0x38, .. new byte[16], 0, 0, 0, 4, .. "Mac!"u8], Ct);
            Assert.Equal([.. Messages.Encryption1, 0x0a, 0, 0, 1], await Type33Server.Read(s, 16, Ct));
            byte[] rekey = Relay.RekeyBody(wrap);
            Wire.Put32(rekey, 0, 1);
            await s.WriteAsync((byte[])[0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x04, 0x4f, .. rekey], Ct);
            using var records = new RecordLayer(wrap);
            records.Install(rekey);
            Assert.Equal(Messages.Encryption2, await Type33Server.Read(s, 8, Ct));
            int length = Wire.U16(await Type33Server.Read(s, 2, Ct));
            offerAtMac = records.Decrypt(await Type33Server.Read(s, length, Ct));
            await s.WriteAsync(records.Encrypt(reply), Ct);
            await Type33Server.Read(s, 1, Ct).ContinueWith(_ => { }, TaskScheduler.Default); // Wait for the client to hang up.
        }

        string path = Path.Combine(Path.GetTempPath(), $"relay-{Guid.NewGuid():n}.jsonl");
        try
        {
            using (var capture = new Capture(path))
            {
                using var relayRsa = RSA.Create(2048);
                var relay = new Relay((IPEndPoint)mac.LocalEndpoint, User, Password, capture, relayRsa, Iterations);
                var (client, downstream) = await Pair();
                using var d = downstream;
                var macTask = FakeMac();
                var serve = relay.Serve(d, 1, Ct);
                using (var c = client)
                {
                    var io = new Transport(c.GetStream(), null);
                    byte[] wrap = await SignIn(io, Password);
                    io.Records = new RecordLayer(wrap);
                    await io.Send("ClientInit", Messages.ClientInit, Ct);
                    Assert.Equal("Mac!"u8.ToArray(), (await io.Bytes(28, Ct))[24..]);
                    await io.Send("SetEncryption(1)", [.. Messages.Encryption1, 0x0a, 0, 0, 1], Ct);
                    var head = await io.Bytes(16, Ct);
                    Assert.Equal(0x44fu, Wire.U32(head, 12));
                    var rekey = await io.Bytes(36, Ct);
                    await io.Send("SetEncryption(2)", Messages.Encryption2, Ct);
                    Assert.Equal(1u, await io.InstallRekey(rekey, Ct));
                    await io.Send("offer", offer, Ct);
                    Assert.Equal(reply, await io.Bytes(reply.Length, Ct));
                }
                await macTask;
                await serve;
            }
            Assert.Equal(offer, offerAtMac);
            string text = await File.ReadAllTextAsync(path, Ct);
            Assert.Contains("\"dir\":\"C>S\",\"phase\":\"record\",\"seq\":0,\"len\":" + offer.Length, text);
            Assert.Contains("\"dir\":\"S>C\",\"phase\":\"record\",\"seq\":0,\"len\":" + reply.Length, text);
            Assert.Contains("\"hex\":\"1c00", text);
            foreach (var key in keys) Assert.DoesNotContain(Convert.ToHexStringLower(key), text);
            Assert.DoesNotContain(Password, text);
        }
        finally
        {
            mac.Stop();
            File.Delete(path);
        }
    }
}
