using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using OrchardScreen.Desktop.Resources;

using OrchardScreen.Media.Audio;

namespace OrchardScreen.Windows.Audio;

/// <summary>One remote audio stream, played on the default multimedia endpoint.
/// The decoder worker owns Write and Dispose; WASAPI reads the buffer on its render thread.</summary>
internal sealed class WasapiPlayback : IAudioOutput
{
    private readonly PcmPlaybackBuffer buffer;
    private readonly MMDevice device;
    private readonly WasapiPlayer output;
    private Exception? renderError;
    private bool started;

    public WasapiPlayback(int sampleRate, int channels, bool recordQueueDepth)
    {
        buffer = new(sampleRate, channels, recordQueueDepth);
        using var endpoints = new MMDeviceEnumerator();
        device = endpoints.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        try
        {
            // IAudioClient3 runs at the engine's minimum period when the stream needs no resampling;
            // otherwise the stream falls back to the 20 ms buffer. Passing true would make Init throw instead.
            output = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode()
                .WithEventSync().WithLatency(20).WithLowLatency().Build();
            try
            {
                output.Init(buffer);
                output.PlaybackStopped += OnStopped;
            }
            catch { output.Dispose(); throw; }
        }
        catch { device.Dispose(); throw; }
    }

    public PcmPlaybackBuffer Buffer => buffer;
    public int DeviceLatencyMs => output.LatencyMilliseconds;
    public bool LowLatency => output.LowLatencyActive;
    public string? LowLatencyUnavailableReason => output.LowLatencyUnavailableReason;
    public double? EndpointMs
    {
        get
        {
            if (!Volatile.Read(ref started)) return null;
            try { return output.CurrentLatency.TotalMilliseconds; }
            catch (COMException) { return null; } // The device can disappear between reads.
        }
    }

    public long Write(ReadOnlySpan<short> samples)
    {
        if (Volatile.Read(ref renderError) is { } error)
            throw new InvalidOperationException(Strings.AudioOutputStopped, error);
        buffer.Write(samples);
        long written = Stopwatch.GetTimestamp();
        if (!started && !samples.IsEmpty)
        {
            output.Play();
            Volatile.Write(ref started, true);
        }
        return written;
    }

    private void OnStopped(object? sender, StoppedEventArgs args) =>
        Volatile.Write(ref renderError, args.Exception);

    public void Dispose()
    {
        output.PlaybackStopped -= OnStopped;
        try { output.Dispose(); }
        finally { device.Dispose(); }
    }
}
