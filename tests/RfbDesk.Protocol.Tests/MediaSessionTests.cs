using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RfbDesk.Protocol.Tests;

public class MediaSessionTests
{
    private static byte[] VideoKey(byte[] offer) =>
        offer.AsSpan(0x80 + Wire.U16(offer, 0x0a) + 46, 46).ToArray();

    [Fact(Timeout = 5000)]
    public async Task LoopbackDeliversTwoStripPicturesFromTheOfferedVideoKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = VideoKey(media.CreateOffer());
        Assert.Equal(MediaState.Negotiating, media.State);
        var changes = new List<MediaState>();
        media.StateChanged += changes.Add;
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var tapped = new List<byte[]>();
        media.VideoPacketTap = packet => tapped.Add(packet.ToArray());
        media.Answered();
        Assert.Equal([MediaState.Active], changes);
        await sender.SendAsync(new byte[] { 1 }, media.LocalAudioEndPoint, ct);
        await sender.SendAsync(new byte[] { 1 }, media.LocalVideoEndPoint, ct);
        long start = Stopwatch.GetTimestamp();
        async Task Send(ushort seq, uint ssrc, byte[] payload, bool marker = false) =>
            await sender.SendAsync(SrtpSender.Protect(key, seq, 0, ssrc, payload, marker, 1200), media.LocalVideoEndPoint, ct);
        await Send(1, 100, [0x60, 1, 0, 8, 0, 2, 0x40, 1, 0, 2, 0x42, 1, 0, 2, 0x44, 1]);
        await Send(2, 100, [0x62, 1, 0x94, 0, 8, 1]);
        // An authenticated duplicate is dropped before the packet tap.
        await Send(2, 100, [0x62, 1, 0x94, 0, 8, 1]);
        await Send(3, 100, [0x62, 1, 0x54, 0, 8, 2], true);
        await Send(1, 101, [0x02, 1, 0, 9, 17], true);
        var idr = await media.Video.ReadAsync(ct);
        var next = await media.Video.ReadAsync(ct);
        Assert.Equal((0, (ushort)8, 1200u, true), (idr.Strip, idr.Don, idr.RtpTimestamp, idr.Irap));
        Assert.Equal((1, (ushort)9, 1200u, false), (next.Strip, next.Don, next.RtpTimestamp, next.Irap));
        Assert.InRange(idr.ArrivedTimestamp, start, next.ArrivedTimestamp);
        Assert.InRange(next.ArrivedTimestamp, start, Stopwatch.GetTimestamp());
        Assert.Equal(Convert.FromHexString("0000000140010000000142010000000144010000000128010102"), idr.Data);
        Assert.Equal(Convert.FromHexString("00000001020111"), next.Data);
        while (media.Stats.AudioPackets == 0) await Task.Delay(1, ct);
        media.Dispose();
        await media.Video.Completion.WaitAsync(ct);
        Assert.Equal(new MediaStats(6, 1, 1, 2, 0, 0, 0, 0, 0, 0, 0), media.Stats);
        Assert.Equal(4, tapped.Count);
        Assert.Equal(Convert.FromHexString("0201000911"), tapped[^1][12..]);
    }

    [Fact(Timeout = 5000)]
    public async Task UnansweredOfferExpiresAndIgnoresALateAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        media.OfferSent(Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency);
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
        media.Answered();
        Assert.Equal(MediaState.Failed, media.State);
    }

    [Fact(Timeout = 5000)]
    public async Task FullVideoChannelFailsOnTheSixtyFifthPicture()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = VideoKey(media.CreateOffer());
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        media.StateChanged += state => { if (state == MediaState.Failed) failed.SetResult(); };
        media.Answered();
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        for (byte i = 0; i < 65; i++)
        {
            byte[] payload = [(byte)(i == 0 ? 40 : 2), 1, 0, i, 1];
            await sender.SendAsync(SrtpSender.Protect(key, i, 0, 10, payload, true), media.LocalVideoEndPoint, ct);
        }
        await failed.Task.WaitAsync(ct);
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal(1, media.Stats.Overflows);
        for (int i = 0; i < 64; i++) Assert.Equal(i, (await media.Video.ReadAsync(ct)).Don);
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion);
    }
}
