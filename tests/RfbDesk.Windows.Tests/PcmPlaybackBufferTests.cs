using System.Runtime.InteropServices;
using RfbDesk.Windows.Audio;

namespace RfbDesk.Windows.Tests;

public class PcmPlaybackBufferTests
{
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
