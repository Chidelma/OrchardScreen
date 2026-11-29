using System.Diagnostics;
using System.Threading.Channels;

namespace RfbDesk.Protocol.Tests;

public class HevcVideoReceiverTests
{
    private readonly HevcVideoReceiver receiver = new();
    private readonly Channel<VideoAccessUnit> output = Channel.CreateUnbounded<VideoAccessUnit>();
    private ulong sequence;
    private const long Start = 100;
    private static long AfterTimeout => Start + Stopwatch.Frequency / 50 + 10;

    private void Send(byte don, int type, long now)
    {
        sequence++;
        byte[] packet = [0x80, 0xe4, 0, (byte)sequence, 0, 0, 0, don, 0, 0, 0, 20, (byte)(type << 1), 1, 0, don, 7];
        receiver.Receive(packet, sequence, now, output.Writer);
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
        if (idle) receiver.Receive(default, 0, AfterTimeout, output.Writer);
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
        receiver.Receive(default, 0, AfterTimeout, output.Writer);
        Send(6, 1, AfterTimeout + 1);
        if (finalType == 20) Assert.Equal([5, 6], ReadDons(1));
        else
        {
            Assert.Empty(ReadDons(1));
            Send(7, 20, AfterTimeout + 2);
            Assert.Equal([7], ReadDons(1));
        }
    }
}
