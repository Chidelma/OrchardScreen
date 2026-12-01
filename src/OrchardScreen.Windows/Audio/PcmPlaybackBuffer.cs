using System.Runtime.InteropServices;
using NAudio.Wave;

namespace OrchardScreen.Windows.Audio;

/// <summary>Buffers decoded PCM for the endpoint's render thread. Underflow is silence.</summary>
internal sealed class PcmPlaybackBuffer : IWaveProvider
{
    private readonly Lock gate = new();
    private readonly short[] ring;
    private readonly int packetSamples;
    private int write, queued;

    public WaveFormat WaveFormat { get; }

    public PcmPlaybackBuffer(int sampleRate, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        WaveFormat = new(sampleRate, 16, channels);
        packetSamples = checked(Math.Max(1, sampleRate / 100) * channels); // 10 ms AAC-ELD packet
        ring = new short[checked(Math.Max(1, sampleRate / 10) * channels)];
    }

    internal void Write(ReadOnlySpan<short> samples)
    {
        if (samples.Length % WaveFormat.Channels != 0)
            throw new ArgumentException("PCM must contain whole interleaved frames.", nameof(samples));
        if (samples.Length > ring.Length) samples = samples[^ring.Length..];
        lock (gate)
        {
            int first = Math.Min(samples.Length, ring.Length - write);
            samples[..first].CopyTo(ring.AsSpan(write));
            samples[first..].CopyTo(ring);
            write = (write + samples.Length) % ring.Length;
            queued = Math.Min(ring.Length, queued + samples.Length);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count % WaveFormat.BlockAlign != 0)
            throw new ArgumentException("WASAPI must request whole PCM frames.", nameof(count));
        var destination = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, count));
        if (destination.IsEmpty) return 0;
        lock (gate)
        {
            int previousStart = (write - queued + ring.Length) % ring.Length;
            int start = previousStart;
            // Leave one packet after this device callback. A second packet of headroom
            // absorbs ordinary variation in the relative timing of packets and callbacks.
            int target = destination.Length + packetSamples;
            if (queued > target + packetSamples)
            {
                queued = target;
                start = (write - queued + ring.Length) % ring.Length;
            }
            int available = Math.Min(queued, destination.Length);
            int first = Math.Min(available, ring.Length - start);
            ring.AsSpan(start, first).CopyTo(destination);
            ring.AsSpan(0, available - first).CopyTo(destination[first..]);
            if (start != previousStart) BlendCut(destination[..available], previousStart);
            queued -= available;
            destination[available..].Clear();
        }
        return count;
    }

    // Crossfade the old and new play positions over 2 ms to avoid an abrupt waveform step.
    private void BlendCut(Span<short> output, int oldPosition)
    {
        int channels = WaveFormat.Channels;
        int frames = Math.Min(WaveFormat.SampleRate / 500, output.Length / channels);
        int i = 0;
        for (int frame = 1; frame <= frames; frame++)
        {
            for (int channel = 0; channel < channels; channel++, i++)
            {
                int old = ring[oldPosition];
                output[i] = (short)(old + (long)(output[i] - old) * frame / frames);
                if (++oldPosition == ring.Length) oldPosition = 0;
            }
        }
    }
}
