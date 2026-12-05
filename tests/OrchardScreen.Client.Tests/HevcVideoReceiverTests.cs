using System.Diagnostics;
using System.Threading.Channels;

namespace OrchardScreen.Client.Tests;

public class HevcVideoReceiverTests
{
    private readonly HevcVideoReceiver receiver = new();
    private Channel<VideoAccessUnit> output = Channel.CreateUnbounded<VideoAccessUnit>();
    private ulong sequence;
    private const long Start = 100;
    private static long AfterTimeout => Start + Stopwatch.Frequency / 50 + 10;

    public HevcVideoReceiverTests() => receiver.Answered(Start);

    private VideoReceiveResult Send(byte don, int type, long now)
    {
        sequence++;
        byte[] packet = [0x80, 0xe4, 0, (byte)sequence, 0, 0, 0, don, 0, 0, 0, 20, (byte)(type << 1), 1, 0, don, 7];
        return receiver.Receive(packet, sequence, now, output);
    }

    private VideoReceiveResult Idle(long now) => receiver.Receive(default, 0, now, output);

    private VideoReceiveResult Fragment(byte seq, byte don, byte flags, long now, byte source = 20, byte? timestamp = null,
        bool? last = null)
    {
        bool marker = last ?? (flags & 0x40) != 0;
        byte[] packet = [0x80, marker ? (byte)0xe4 : (byte)100, 0, seq, 0, 0, 0, timestamp ?? don, 0, 0, 0, source,
            0x62, 1, (byte)(flags | 1), 0, don, 7];
        return receiver.Receive(packet, seq, now, output);
    }

    [Fact]
    public void ReofferDuringRetryKeepsTheFirstAnswersCanvasDeadline()
    {
        var retry = new HevcVideoReceiver(retry: true);
        retry.RequireInitialCanvas();
        retry.Answered(Start);
        retry.StartStream(new(2, 2, 2, 2, 0, 0, []), false);
        retry.Answered(Start + 2 * Stopwatch.Frequency);
        long cutoff = Start + Stopwatch.Frequency * 7 / 2;
        Assert.Null(retry.Receive(default, 0, cutoff - Stopwatch.Frequency / 1000, output).EndReason);
        Assert.Equal(MediaEndReason.FirstPictureTimeout, retry.Receive(default, 0, cutoff, output).EndReason);
    }

    [Fact]
    public void PictureEndCanRequestARefreshWhileItsLateFragmentStillRepairsThePicture()
    {
        Send(1, 20, Start);
        Assert.Equal([1], ReadDons(0));
        Fragment(2, 2, 0x80, Start + 1);
        var end = Fragment(4, 2, 0x40, Start + 2);
        Assert.True(end.RequestRefresh);
        receiver.EarlyRefreshSent(Assert.IsType<FragmentGap>(end.EarlyRefresh), Start + 2);
        Assert.False(end.PictureLost);
        Assert.Equal(0, end.Generation);
        Assert.False(Fragment(3, 2, 0, Start + 3).RequestRefresh);
        Assert.Equal([2], ReadDons(0));

        // The next gap is unrelated. It gets no second speculative FIR during the cooldown,
        // but its confirmed loss still requests a new reference immediately.
        Fragment(5, 3, 0x80, Start + 4);
        Assert.False(Fragment(7, 3, 0x40, Start + 5).RequestRefresh);
        Assert.True(Idle(AfterTimeout).RequestRefresh);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfirmedLossReusesOnlyAnEarlyFirThatReachedTheSocket(bool sent)
    {
        Send(1, 20, Start);
        Fragment(2, 2, 0x80, Start + 1);
        var end = Fragment(5, 2, 0x40, Start + 2);
        var gap = Assert.IsType<FragmentGap>(end.EarlyRefresh);
        Assert.Equal(new FragmentGap(20, 3, 5), gap);
        if (sent) receiver.EarlyRefreshSent(gap, Start + 3);
        // One of two missing fragments arrives. The remaining hole belongs to the same request.
        Fragment(3, 2, 0, Start + 4);
        var loss = Idle(AfterTimeout);
        Assert.True(loss.PictureLost);
        Assert.Equal(1, loss.Generation);
        Assert.Equal(!sent, loss.RequestRefresh);
        Assert.Null(loss.EarlyRefresh);
        Assert.True(Idle(AfterTimeout + Stopwatch.Frequency).RequestRefresh);
    }

    [Fact]
    public void ReorderingThatResolvesBeforeTheMarkerNeedsNoFir()
    {
        Send(1, 20, Start);
        Fragment(2, 2, 0x80, Start + 1);
        Assert.False(Fragment(4, 2, 0, Start + 2).RequestRefresh);
        Assert.False(Fragment(3, 2, 0, Start + 3).RequestRefresh);
        Assert.False(Fragment(5, 2, 0x40, Start + 4).RequestRefresh);
        Assert.Equal([1, 2], ReadDons(0));
    }

    [Theory]
    [InlineData(21, 2, 2, true)]  // Another strip cannot order a returning base IDR behind its gap.
    [InlineData(20, 3, 2, true)]  // A different picture number.
    [InlineData(20, 2, 3, true)]  // A different source timestamp.
    [InlineData(20, 2, 2, false)] // FU end without an RTP picture marker.
    public void OnlyTheEndOfTheOpenBasePictureCanRequestEarlyFir(byte source, byte endDon, byte endTimestamp, bool marker)
    {
        Send(1, 20, Start);
        Fragment(2, 2, 0x80, Start + 1, source);
        Assert.False(Fragment(4, endDon, 0x40, Start + 2, source, endTimestamp, marker).RequestRefresh);
    }

    private int[] ReadDons(int generation)
    {
        var result = new List<int>();
        while (output.Reader.TryRead(out var picture))
        {
            Assert.Equal(generation, picture.Generation);
            result.Add(picture.Don);
        }
        return result.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompleteIdrWaitingAfterMissingDonSurvivesExpiry(bool idle)
    {
        Send(1, 20, Start);
        Assert.Equal([1], ReadDons(0));
        Send(3, 20, Start + 1);
        if (idle) receiver.Receive(default, 0, AfterTimeout, output);
        Send(4, 1, AfterTimeout + 1);
        Assert.Equal([3, 4], ReadDons(1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public void OnlyAnIdrAfterTheLastExpiredGapCanRestartDecoding(int finalType)
    {
        Send(1, 20, Start);
        Assert.Equal([1], ReadDons(0));
        Send(3, 20, Start + 1);
        Send(5, finalType, Start + 2);
        receiver.Receive(default, 0, AfterTimeout, output);
        Send(6, 1, AfterTimeout + 1);
        if (finalType == 20) Assert.Equal([5, 6], ReadDons(1));
        else
        {
            Assert.Empty(ReadDons(1));
            Send(7, 20, AfterTimeout + 2);
            Assert.Equal([7], ReadDons(1));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IncompleteInitialCanvasRequestsARefreshOnAnIdleConnection(bool hasInitialIdr)
    {
        receiver.RequireInitialCanvas();
        Send(1, hasInitialIdr ? 20 : 1, Start);
        Assert.Equal(hasInitialIdr, output.Reader.TryRead(out _));

        // A partial first canvas and a stream that started between IDRs both have video to recover.
        long deadline = Start + 5 * Stopwatch.Frequency;
        Assert.Equal(new VideoReceiveResult(0, false, false, null), Idle(deadline));
        long recovery = deadline + Stopwatch.Frequency / 1000;
        Assert.Equal(new VideoReceiveResult(1, true, true, null), Idle(recovery));
        Assert.False(Idle(recovery + Stopwatch.Frequency / 2).RequestRefresh);
        Assert.True(Idle(recovery + Stopwatch.Frequency).RequestRefresh);
        Assert.Equal(new VideoReceiveResult(1, false, false, MediaEndReason.RecoveryTimeout),
            Idle(recovery + 3 * Stopwatch.Frequency));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryDeadlineIncludesWaitingForVisibleStrips(bool receivesIdr)
    {
        Send(1, 20, Start);
        Assert.Equal([1], ReadDons(0));
        receiver.RequestRecovery(0, Start);
        receiver.RequestRecovery(0, Start + Stopwatch.Frequency);
        if (receivesIdr)
        {
            Send(2, 20, Start + Stopwatch.Frequency);
            Assert.Equal([2], ReadDons(1));
        }
        receiver.ConfirmCanvas(0); // A stale canvas cannot finish this recovery.
        Assert.Null(Idle(Start + 2 * Stopwatch.Frequency).EndReason);
        Assert.Equal(new VideoReceiveResult(1, false, false, MediaEndReason.RecoveryTimeout),
            Idle(Start + 3 * Stopwatch.Frequency));
        Assert.Equal(0, receiver.CompletedRecoveries);
    }

    [Fact]
    public void RepeatedOverflowKeepsTheDeadlineOfTheFirstMissingCanvas()
    {
        receiver.RequireInitialCanvas();
        output = Channel.CreateBounded<VideoAccessUnit>(1);
        Send(1, 20, Start);
        long overflow = Start + 1;
        Assert.Equal(new VideoReceiveResult(1, true, true, null), Send(2, 1, overflow));
        Send(3, 20, overflow + 1); // The decoder still has not consumed this replacement.
        Assert.Equal(new VideoReceiveResult(2, true, false, null), Send(4, 1, overflow + 2));
        Assert.Empty(ReadDons(2));
        Assert.Equal(2, receiver.Overflows);
        Assert.Equal(1, receiver.RecoveryAttempts);
        Assert.True(Idle(overflow + Stopwatch.Frequency).RequestRefresh);
        receiver.ConfirmCanvas(1);
        Assert.Null(Idle(overflow + 3 * Stopwatch.Frequency - 1).EndReason);
        Assert.Equal(new VideoReceiveResult(2, false, false, MediaEndReason.RecoveryTimeout),
            Idle(overflow + 3 * Stopwatch.Frequency));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompleteInitialCanvasAndCaptureOnlyStreamsMayStayIdle(bool display)
    {
        if (display) receiver.RequireInitialCanvas();
        Send(1, 20, Start);
        if (display) receiver.ConfirmCanvas(0);
        Assert.Equal(new VideoReceiveResult(0, false, false, null), Idle(Start + 10 * Stopwatch.Frequency));
    }
}
