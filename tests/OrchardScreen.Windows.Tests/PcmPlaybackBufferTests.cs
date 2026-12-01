using System.Runtime.InteropServices;
using OrchardScreen.Windows.Audio;

namespace OrchardScreen.Windows.Tests;

public class PcmPlaybackBufferTests
{
    private static short[] Packet(short level) =>
        Enumerable.Range(0, 960).Select(i => i % 2 == 0 ? level : (short)-level).ToArray();

    private static short[] Read(PcmPlaybackBuffer buffer, int frames)
    {
        var bytes = new byte[frames * 4];
        Assert.Equal(bytes.Length, buffer.Read(bytes, 0, bytes.Length));
        return MemoryMarshal.Cast<byte, short>(bytes).ToArray();
    }

    [Fact]
    public void SixtyMillisecondsOfBacklogCatchesUpAndBlendsTheCut()
    {
        var buffer = new PcmPlaybackBuffer(48000, 2);
        for (short i = 1; i <= 6; i++) buffer.Write(Packet((short)(1000 * i)));

        var output = Read(buffer, 480);
        Assert.InRange(output[0], (short)1000, (short)1100);
        Assert.Equal(-output[0], output[1]);
        Assert.InRange(output[2 * 48], (short)2900, (short)3100);
        Assert.Equal(-output[2 * 48], output[2 * 48 + 1]);
        Assert.Equal(Packet(5000)[(2 * 96)..], output[(2 * 96)..]);
        buffer.Write(Packet(7000));
        Assert.Equal(Packet(6000), Read(buffer, 480));
        Assert.Equal(Packet(7000), Read(buffer, 480));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TwoExtraPacketsOfJitterPreserveEverySample(int packetsPerRead)
    {
        var buffer = new PcmPlaybackBuffer(48000, 2);
        var packets = Enumerable.Range(1, packetsPerRead + 2).Select(i => Packet((short)i)).ToArray();
        foreach (var packet in packets) buffer.Write(packet);
        Assert.Equal(packets.Take(packetsPerRead).SelectMany(p => p), Read(buffer, packetsPerRead * 480));
        Assert.Equal(packets[^2], Read(buffer, 480));
        Assert.Equal(packets[^1], Read(buffer, 480));
    }

    [Fact]
    public void WraparoundOverflowRetainsRecentStereoFramesAndUnderflowAddsSilence()
    {
        var buffer = new PcmPlaybackBuffer(40, 2); // four stereo frames
        buffer.Write([1, -1, 2, -2, 3, -3]);
        var head = new byte[4];
        Assert.Equal(head.Length, buffer.Read(head, 0, head.Length));
        Assert.Equal(new short[] { 1, -1 }, MemoryMarshal.Cast<byte, short>(head).ToArray());
        buffer.Write([4, -4, 5, -5, 6, -6]);
        var output = new byte[24];
        Array.Fill(output, (byte)0xff);
        Assert.Equal(20, buffer.Read(output, 2, 20));
        Assert.Equal(new short[] { -1, 3, -3, 4, -4, 5, -5, 6, -6, 0, 0, -1 },
            MemoryMarshal.Cast<byte, short>(output).ToArray());
    }

    [Fact]
    public void OversizedWriteKeepsOnlyTheTailAndRejectsPartialFrames()
    {
        var buffer = new PcmPlaybackBuffer(20, 2);
        Assert.Throws<ArgumentException>(() => buffer.Write([1]));
        buffer.Write([1, 2, 3, 4, 5, 6, 7, 8]);
        var output = new byte[8];
        buffer.Read(output, 0, output.Length);
        Assert.Equal(new short[] { 5, 6, 7, 8 }, MemoryMarshal.Cast<byte, short>(output).ToArray());
    }
}
