using System.Runtime.InteropServices;
using NAudio.Wave;

namespace OrchardScreen.Windows.Audio;

/// <summary>Cumulative playback events. Concealed frames include the silence after a concealment decays.
/// Overflow frames were written but overwritten or truncated before the device read them.</summary>
internal readonly record struct PcmPlaybackStats(long Underruns, long ConcealedFrames, long CatchUpCuts, long CutFrames,
    long OverflowFrames = 0);

/// <summary>Buffers decoded PCM for the endpoint's render thread without adding a start threshold.
/// An underrun plays the last 10 ms of output backwards while it fades out, then silence;
/// resumed audio crossfades in over 2 ms, continuing across device reads.</summary>
internal sealed class PcmPlaybackBuffer : IWaveProvider
{
    private readonly Lock gate = new();
    private readonly short[] ring;
    private readonly short[] played; // the last 10 ms handed to the device, a ring ending before playedNext
    private readonly short[] tail; // the output before an underrun, newest first
    private readonly int packetSamples, fadeFrames, concealFrames;
    private int write, queued, playedNext;
    // Playback starts in the silent state, so the first audio fades in and is not counted as an underrun.
    private bool concealing = true;
    private int concealed; // frames since the underrun, saturating at concealFrames
    private int faded; // frames of the current fade-in, saturating at fadeFrames
    private long underruns, concealedFrames, catchUpCuts, cutFrames, overflowFrames;
    // About 10 s of device reads between samples. Without metrics the depth is not recorded.
    internal const int MaxQueueSamples = 1024;
    private double[] queueMs, spareQueueMs;
    private int sampleCount;

    public WaveFormat WaveFormat { get; }

    public PcmPlaybackBuffer(int sampleRate, int channels, bool recordQueueDepth = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        queueMs = recordQueueDepth ? new double[MaxQueueSamples] : [];
        spareQueueMs = recordQueueDepth ? new double[MaxQueueSamples] : [];
        WaveFormat = new(sampleRate, 16, channels);
        packetSamples = checked(Math.Max(1, sampleRate / 100) * channels); // 10 ms AAC-ELD packet
        ring = new short[checked(Math.Max(1, sampleRate / 10) * channels)];
        fadeFrames = Math.Max(1, sampleRate / 500);
        concealFrames = Math.Max(1, sampleRate / 100);
        played = new short[concealFrames * channels];
        tail = new short[concealFrames * channels];
        concealed = concealFrames;
        faded = fadeFrames;
    }

    internal void Write(ReadOnlySpan<short> samples)
    {
        int channels = WaveFormat.Channels;
        if (samples.Length % channels != 0)
            throw new ArgumentException("PCM must contain whole interleaved frames.", nameof(samples));
        lock (gate)
        {
            if (samples.Length > ring.Length)
            {
                overflowFrames += (samples.Length - ring.Length) / channels;
                samples = samples[^ring.Length..];
            }
            int first = Math.Min(samples.Length, ring.Length - write);
            samples[..first].CopyTo(ring.AsSpan(write));
            samples[first..].CopyTo(ring);
            write = (write + samples.Length) % ring.Length;
            int total = queued + samples.Length;
            if (total > ring.Length) overflowFrames += (total - ring.Length) / channels;
            queued = Math.Min(ring.Length, total);
        }
    }

    internal PcmPlaybackStats Stats
    {
        get { lock (gate) return new(underruns, concealedFrames, catchUpCuts, cutFrames, overflowFrames); }
    }

    /// <summary>Milliseconds of PCM queued at each device read since the previous call, up to <see cref="MaxQueueSamples"/>.</summary>
    internal List<double> TakeQueueSamples()
    {
        // SessionAudio serializes samplers. Copy on the sampler after returning the spare to WASAPI.
        int count;
        double[] taken;
        lock (gate)
        {
            (spareQueueMs, queueMs) = (queueMs, spareQueueMs);
            taken = spareQueueMs;
            (count, sampleCount) = (sampleCount, 0);
        }
        return [.. taken.AsSpan(0, count)];
    }

    public int Read(Span<byte> buffer)
    {
        if (buffer.Length % WaveFormat.BlockAlign != 0)
            throw new ArgumentException("WASAPI must request whole PCM frames.", nameof(buffer));
        var destination = MemoryMarshal.Cast<byte, short>(buffer);
        if (destination.IsEmpty) return 0;
        int channels = WaveFormat.Channels;
        lock (gate)
        {
            if (sampleCount < queueMs.Length) queueMs[sampleCount++] = queued / channels * 1000.0 / WaveFormat.SampleRate;
            int previousStart = (write - queued + ring.Length) % ring.Length;
            int start = previousStart;
            // Leave one packet after this device callback. A second packet of headroom
            // absorbs ordinary variation in the relative timing of packets and callbacks.
            int target = destination.Length + packetSamples;
            if (queued > target + packetSamples)
            {
                catchUpCuts++;
                cutFrames += (queued - target) / channels;
                queued = target;
                start = (write - queued + ring.Length) % ring.Length;
            }
            int available = Math.Min(queued, destination.Length);
            int first = Math.Min(available, ring.Length - start);
            ring.AsSpan(start, first).CopyTo(destination);
            ring.AsSpan(0, available - first).CopyTo(destination[first..]);
            if (available > 0)
            {
                var real = destination[..available];
                if (concealing)
                {
                    concealing = false;
                    faded = 0;
                }
                // A fade-in from the concealment also covers a catch-up cut.
                if (faded < fadeFrames) FadeIn(real);
                else if (start != previousStart) BlendCut(real, previousStart);
                Remember(real);
            }
            queued -= available;
            if (available < destination.Length)
            {
                if (!concealing) BeginConcealment();
                var hidden = destination[available..];
                for (int i = 0; i < hidden.Length; i += channels) Conceal(hidden.Slice(i, channels));
                Remember(hidden);
                concealedFrames += hidden.Length / channels;
            }
        }
        return buffer.Length;
    }

    private void Remember(ReadOnlySpan<short> output)
    {
        if (output.Length > played.Length) output = output[^played.Length..];
        int first = Math.Min(output.Length, played.Length - playedNext);
        output[..first].CopyTo(played.AsSpan(playedNext));
        output[first..].CopyTo(played);
        playedNext = (playedNext + output.Length) % played.Length;
    }

    // Concealment starts from what the device actually played, including earlier concealment and fades.
    private void BeginConcealment()
    {
        concealing = true;
        concealed = 0;
        faded = fadeFrames;
        underruns++;
        int channels = WaveFormat.Channels;
        for (int i = 0, newest = playedNext; i < tail.Length; i += channels)
        {
            newest = (newest - channels + played.Length) % played.Length;
            played.AsSpan(newest, channels).CopyTo(tail.AsSpan(i));
        }
    }

    // Mirroring the newest audio keeps the waveform continuous where real audio stops.
    private void Conceal(Span<short> frame)
    {
        if (concealed == concealFrames)
        {
            frame.Clear();
            return;
        }
        int channels = WaveFormat.Channels;
        for (int channel = 0; channel < channels; channel++)
            frame[channel] = (short)((long)tail[concealed * channels + channel] * (concealFrames - concealed) / concealFrames);
        concealed++;
    }

    private void FadeIn(Span<short> output)
    {
        int channels = WaveFormat.Channels;
        Span<short> hidden = stackalloc short[channels];
        for (int i = 0; i < output.Length && faded < fadeFrames; i += channels)
        {
            Conceal(hidden);
            faded++;
            for (int channel = 0; channel < channels; channel++)
                output[i + channel] = (short)(hidden[channel] + (long)(output[i + channel] - hidden[channel]) * faded / fadeFrames);
        }
    }

    // Crossfade the old and new play positions over 2 ms to avoid an abrupt waveform step.
    private void BlendCut(Span<short> output, int oldPosition)
    {
        int channels = WaveFormat.Channels;
        int frames = Math.Min(fadeFrames, output.Length / channels);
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
