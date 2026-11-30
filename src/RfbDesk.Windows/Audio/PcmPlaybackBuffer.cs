using System.Runtime.InteropServices;
using NAudio.Wave;

namespace RfbDesk.Windows.Audio;

/// <summary>Single audio decoder feeding the endpoint's render thread. Underflow is silence.
/// On overflow keep the most recent whole frames so sound stays close to the picture.</summary>
internal sealed class PcmPlaybackBuffer : IWaveProvider
{
    private readonly Lock gate = new();
    private readonly short[] ring;
    private int write, queued;

    public WaveFormat WaveFormat { get; }

    public PcmPlaybackBuffer(int sampleRate, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        WaveFormat = new(sampleRate, 16, channels);
        ring = new short[checked(Math.Max(1, sampleRate / 10) * channels)]; // at most 100 ms of live audio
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
        lock (gate)
        {
            int start = (write - queued + ring.Length) % ring.Length;
            int available = Math.Min(queued, destination.Length);
            int first = Math.Min(available, ring.Length - start);
            ring.AsSpan(start, first).CopyTo(destination);
            ring.AsSpan(0, available - first).CopyTo(destination[first..]);
            queued -= available;
            destination[available..].Clear();
        }
        return count;
    }
}
