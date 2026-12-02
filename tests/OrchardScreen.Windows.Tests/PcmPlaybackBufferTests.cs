using System.Runtime.InteropServices;
using OrchardScreen.Windows.Audio;

namespace OrchardScreen.Windows.Tests;

public class PcmPlaybackBufferTests
{
    private const int Frames = 480, Fade = 96; // 10 ms packet and 2 ms crossfade at 48 kHz

    private static short[] Packet(short level) =>
        Enumerable.Range(0, 2 * Frames).Select(i => i % 2 == 0 ? level : (short)-level).ToArray();

    // Left rises 1000..1479 and right mirrors it, so a reversed frame is recognizable.
    private static short[] Ramp() =>
        Enumerable.Range(0, Frames).SelectMany(f => new[] { (short)(1000 + f), (short)-(1000 + f) }).ToArray();

    private static short[] Read(PcmPlaybackBuffer buffer, int frames)
    {
        var bytes = new byte[frames * 4];
        Assert.Equal(bytes.Length, buffer.Read(bytes));
        return MemoryMarshal.Cast<byte, short>(bytes).ToArray();
    }

    /// <summary>A buffer that has played audio and drained, so the next read is not the initial fade-in.</summary>
    private static PcmPlaybackBuffer Playing()
    {
        var buffer = new PcmPlaybackBuffer(48000, 2);
        buffer.Write(Packet(1));
        Read(buffer, Frames);
        return buffer;
    }

    [Fact]
    public void DisabledMetricsDoNotCollectQueueDepth()
    {
        var buffer = new PcmPlaybackBuffer(48000, 2, recordQueueDepth: false);
        Read(buffer, Frames);
        Assert.Empty(buffer.TakeQueueSamples());
    }

    [Fact]
    public void FirstAudioFadesInWithoutCountingAnUnderrun()
    {
        var buffer = new PcmPlaybackBuffer(48000, 2);
        buffer.Write(Packet(4800));
        var output = Read(buffer, Frames);
        Assert.Equal(new short[] { 50, -50 }, output[..2]);
        Assert.Equal(Packet(4800)[(2 * (Fade - 1))..], output[(2 * (Fade - 1))..]);
        Assert.Equal(0, buffer.Stats.Underruns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnderrunPlaysTheNewestAudioBackwardsWhileFadingOut(bool drainedByEarlierRead)
    {
        var buffer = Playing();
        var ramp = Ramp();
        buffer.Write(ramp);
        short[] output = drainedByEarlierRead
            ? [.. Read(buffer, Frames), .. Read(buffer, Frames)]
            : Read(buffer, 2 * Frames);

        Assert.Equal(ramp, output[..(2 * Frames)]);
        var hidden = output[(2 * Frames)..];
        // The first concealed frame repeats the last real frame, so the waveform does not step to zero.
        Assert.Equal(new short[] { 1479, -1479 }, hidden[..2]);
        for (int k = 0; k < Frames; k++)
        {
            short expected = (short)((1479 - k) * (long)(Frames - k) / Frames);
            Assert.Equal(expected, hidden[2 * k]);
            Assert.Equal(-expected, hidden[2 * k + 1]);
        }
        Assert.Equal(new(1, Frames, 0, 0), buffer.Stats);

        Assert.All(Read(buffer, Frames), sample => Assert.Equal(0, sample));
        Assert.Equal(new(1, 2 * Frames, 0, 0), buffer.Stats);
    }

    [Fact]
    public void ResumedAudioCrossfadesFromTheConcealment()
    {
        var buffer = Playing();
        buffer.Write(Ramp());
        Read(buffer, Frames);
        Read(buffer, Frames / 2); // underrun: concealment frames 0..239
        buffer.Write(Packet(5000));
        var output = Read(buffer, Frames);

        for (int j = 0; j < Fade; j++)
        {
            int k = Frames / 2 + j;
            long hidden = (1479 - k) * (long)(Frames - k) / Frames;
            short expected = (short)(hidden + (5000 - hidden) * (j + 1) / Fade);
            Assert.Equal(expected, output[2 * j]);
            Assert.Equal(-expected, output[2 * j + 1]);
        }
        Assert.Equal(Packet(5000)[(2 * Fade)..], output[(2 * Fade)..]);
        Assert.Equal(1, buffer.Stats.Underruns);
    }

    [Fact]
    public void FadeInIsTheSameWhenTheDeviceReadsInSmallerPieces()
    {
        static short[] Resumed(params int[] reads)
        {
            var buffer = Playing();
            buffer.Write(Ramp());
            Read(buffer, Frames);
            Read(buffer, Frames / 2); // underrun
            buffer.Write(Packet(5000));
            return reads.SelectMany(frames => Read(buffer, frames)).ToArray();
        }
        Assert.Equal(Resumed(Fade + 4), Resumed(Fade / 2, 1, Fade / 2 + 3));

        static short[] Started(params int[] reads)
        {
            var buffer = new PcmPlaybackBuffer(48000, 2);
            buffer.Write(Packet(4800));
            return reads.SelectMany(frames => Read(buffer, frames)).ToArray();
        }
        Assert.Equal(Started(Fade), Started(Fade / 2, Fade / 2));
    }

    [Fact]
    public void RepeatedUnderrunMirrorsWhatWasPlayedNotOlderQueuedAudio()
    {
        var buffer = Playing();
        buffer.Write(Packet(24000));
        Read(buffer, Frames);
        Read(buffer, 2 * Frames); // concealment decays to silence
        buffer.Write(Packet(-24000)[..(2 * Fade)]);
        var output = Read(buffer, Frames);

        // The fade-in reaches -24000; the next underrun repeats it, then mirrors the silence before it.
        Assert.Equal(-24000, output[2 * (Fade - 1)]);
        Assert.Equal(-24000, output[2 * Fade]);
        Assert.All(output.Where((_, i) => i % 2 == 0), left => Assert.True(left <= 0));
        Assert.All(output[(2 * 2 * Fade)..], sample => Assert.Equal(0, sample));
        Assert.Equal(2, buffer.Stats.Underruns);
    }

    [Fact]
    public void ResumingWithABacklogCrossfadesFromTheConcealmentIntoTheCatchUpPosition()
    {
        var buffer = Playing();
        buffer.Write(Ramp());
        Read(buffer, Frames);
        Read(buffer, Frames / 2); // concealment frames 0..239
        for (short i = 1; i <= 6; i++) buffer.Write(Packet((short)(1000 * i)));
        var output = Read(buffer, Frames);

        int k = Frames / 2;
        long hidden = (1479 - k) * (long)(Frames - k) / Frames;
        Assert.Equal((short)(hidden + (5000 - hidden) / Fade), output[0]);
        Assert.Equal(Packet(5000)[(2 * (Fade - 1))..], output[(2 * (Fade - 1))..]);
        Assert.Equal(Packet(6000), Read(buffer, Frames));
        Assert.Equal(new(1, Frames / 2, 1, 4 * Frames, 0), buffer.Stats);
    }

    [Fact]
    public void WritesBeyondTheRingCountAsOverflow()
    {
        var buffer = Playing();
        for (int i = 0; i < 12; i++) buffer.Write(Packet(1));
        Assert.Equal(2 * Frames, buffer.Stats.OverflowFrames);
        buffer.Write(new short[2 * 4800 + 2 * 10]);
        Assert.Equal(2 * Frames + 10 + 4800, buffer.Stats.OverflowFrames);
    }

    [Fact]
    public void SixtyMillisecondsOfBacklogCatchesUpAndBlendsTheCut()
    {
        var buffer = Playing();
        for (short i = 1; i <= 6; i++) buffer.Write(Packet((short)(1000 * i)));

        var output = Read(buffer, Frames);
        Assert.InRange(output[0], (short)1000, (short)1100);
        Assert.Equal(-output[0], output[1]);
        Assert.InRange(output[2 * 48], (short)2900, (short)3100);
        Assert.Equal(-output[2 * 48], output[2 * 48 + 1]);
        Assert.Equal(Packet(5000)[(2 * Fade)..], output[(2 * Fade)..]);
        buffer.Write(Packet(7000));
        Assert.Equal(Packet(6000), Read(buffer, Frames));
        Assert.Equal(Packet(7000), Read(buffer, Frames));
        Assert.Equal(new(0, 0, 1, 4 * Frames), buffer.Stats);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TwoExtraPacketsOfJitterPreserveEverySample(int packetsPerRead)
    {
        var buffer = Playing();
        var packets = Enumerable.Range(1, packetsPerRead + 2).Select(i => Packet((short)i)).ToArray();
        foreach (var packet in packets) buffer.Write(packet);
        Assert.Equal(packets.Take(packetsPerRead).SelectMany(p => p), Read(buffer, packetsPerRead * Frames));
        Assert.Equal(packets[^2], Read(buffer, Frames));
        Assert.Equal(packets[^1], Read(buffer, Frames));
        Assert.Equal(default, buffer.Stats);
    }

    [Fact]
    public void QueueSamplesReportTheDepthAtEachDeviceRead()
    {
        var buffer = new PcmPlaybackBuffer(48000, 2, recordQueueDepth: true);
        buffer.Write(Packet(1));
        buffer.Write(Packet(2));
        Read(buffer, Frames);
        Read(buffer, Frames);
        Assert.Equal(new[] { 20.0, 10.0 }, buffer.TakeQueueSamples());
        Assert.Empty(buffer.TakeQueueSamples());
    }

    [Fact]
    public void QueueSamplesStopGrowingWithoutASampler()
    {
        var buffer = new PcmPlaybackBuffer(48000, 2, recordQueueDepth: true);
        for (int i = 0; i < PcmPlaybackBuffer.MaxQueueSamples + 10; i++) Read(buffer, Frames);
        Assert.Equal(PcmPlaybackBuffer.MaxQueueSamples, buffer.TakeQueueSamples().Count);
        Read(buffer, Frames);
        Assert.Single(buffer.TakeQueueSamples());
    }

    [Fact]
    public void WraparoundOverflowRetainsRecentStereoFramesAndUnderflowConceals()
    {
        var buffer = new PcmPlaybackBuffer(40, 2); // four stereo frames; one-frame fade and concealment
        buffer.Write([1, -1, 2, -2, 3, -3]);
        var head = new byte[4];
        Assert.Equal(head.Length, buffer.Read(head));
        Assert.Equal(new short[] { 1, -1 }, MemoryMarshal.Cast<byte, short>(head).ToArray());
        buffer.Write([4, -4, 5, -5, 6, -6]);
        var output = new byte[24];
        Array.Fill(output, (byte)0xff);
        Assert.Equal(20, buffer.Read(output.AsSpan(2, 20)));
        Assert.Equal(new short[] { -1, 3, -3, 4, -4, 5, -5, 6, -6, 6, -6, -1 },
            MemoryMarshal.Cast<byte, short>(output).ToArray());
        Assert.Equal(new(1, 1, 0, 0, 1), buffer.Stats); // the second write overwrote frame 2 unread
    }

    [Fact]
    public void OversizedWriteKeepsOnlyTheTailAndRejectsPartialFrames()
    {
        var buffer = new PcmPlaybackBuffer(20, 2);
        Assert.Throws<ArgumentException>(() => buffer.Write([1]));
        buffer.Write([1, 2, 3, 4, 5, 6, 7, 8]);
        var output = new byte[8];
        buffer.Read(output);
        Assert.Equal(new short[] { 5, 6, 7, 8 }, MemoryMarshal.Cast<byte, short>(output).ToArray());
    }
}
