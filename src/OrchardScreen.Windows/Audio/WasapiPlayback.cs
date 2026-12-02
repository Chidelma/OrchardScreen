using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace OrchardScreen.Windows.Audio;

/// <summary>One remote audio stream, played on the default multimedia endpoint.
/// The decoder worker owns Write and Dispose; WASAPI reads the buffer on its render thread.</summary>
internal sealed class WasapiPlayback : IDisposable
{
    private readonly PcmPlaybackBuffer buffer;
    private readonly MMDevice device;
    private readonly WasapiPlayer output;
    private Exception? renderError;
    private bool started;

    public WasapiPlayback(int sampleRate, int channels)
    {
        buffer = new(sampleRate, channels);
        using var endpoints = new MMDeviceEnumerator();
        device = endpoints.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        try
        {
            output = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode()
                .WithEventSync().WithLatency(20).Build();
            try
            {
                output.Init(buffer);
                output.PlaybackStopped += OnStopped;
            }
            catch { output.Dispose(); throw; }
        }
        catch { device.Dispose(); throw; }
    }

    internal PcmPlaybackBuffer Buffer => buffer;
    internal int DeviceLatencyMs => output.LatencyMilliseconds;
    internal bool LowLatency => output.LowLatencyActive;
    internal double? EndpointMs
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
            throw new InvalidOperationException("The Windows audio output stopped.", error);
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
