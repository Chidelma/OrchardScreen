using System.Net;
using System.Net.Sockets;
using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class AuthenticationTests
{
    [Fact]
    public void ChallengeEnvelopeHasLiveHeaderAndExactNestedBoundaries()
    {
        // On the test Mac: total=1165, marker=2, u16 x=1159, u32 payload_len=1155.
        var packet = new byte[1165];
        Convert.FromHexString("00000002048700000483000200").CopyTo(packet, 0);
        Assert.Equal(1155, Type33.Inner(packet).Length);
        Assert.Equal(new byte[] { 0, 2, 0 }, Type33.Inner(packet)[..3].ToArray());
        packet[5]--;
        Assert.Throws<InvalidDataException>(() => Type33.Inner(packet));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalProofRequiresMatchingM2(bool liveEnvelope)
    {
        var m2 = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        byte[] fields = [64, .. m2, 16, .. new byte[16 + 2 + 4]];
        int prefix = liveEnvelope ? 10 : 9;
        var packet = new byte[prefix + fields.Length];
        if (liveEnvelope) Wire.Put16(packet, 4, fields.Length + 4);
        else Wire.Put32(packet, 1, (uint)fields.Length + 4);
        Wire.Put32(packet, prefix - 4, (uint)fields.Length);
        fields.CopyTo(packet, prefix);
        Type33.Verify(packet, m2);
        packet[prefix + 1]++;
        Assert.Contains("M2 mismatch", Assert.Throws<InvalidDataException>(() => Type33.Verify(packet, m2)).Message);
    }

    [Fact]
    public void EmptyFinalProofMeansTheMacRejectedTheCredentials()
    {
        // Live wrong password: the final-proof packet is total=2 followed by 00 00.
        Assert.Throws<System.Security.Authentication.AuthenticationException>(() => Type33.Verify(new byte[2], new byte[64]));
    }

    [Fact(Timeout = 5000)]
    public async Task MissingType33ClosesWithoutSendingASelector()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var session = new RfbSession(new("127.0.0.1", "fixture", ((IPEndPoint)listener.LocalEndpoint).Port));
        var connect = session.ConnectAsync(_ => throw new InvalidOperationException("Unexpected password request."), ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var stream = server.GetStream();
        await stream.WriteAsync(Messages.Banner, ct);
        var banner = new byte[12];
        await stream.ReadExactlyAsync(banner, ct);
        Assert.Equal("RFB 003.889\n", Encoding.ASCII.GetString(banner));
        await stream.WriteAsync(new byte[] { 2, 30, 36 }, ct);
        Assert.Contains("did not offer required security type 33", (await Assert.ThrowsAsync<NotSupportedException>(() => connect)).Message);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], ct));
    }
}
