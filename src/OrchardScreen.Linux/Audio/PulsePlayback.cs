using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using OrchardScreen.Media.Audio;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Linux;

/// <summary>One remote audio stream on the default output, through PulseAudio's simple API, which PipeWire also
/// serves. A playback thread pulls 10 ms periods from the buffer; pa_simple_write blocks while the server holds
/// <see cref="TargetMs"/> of audio, which paces the thread. The decoder worker owns Write and Dispose.</summary>
internal sealed partial class PulsePlayback : IAudioOutput
{
    private const string Simple = "libpulse-simple.so.0", Pulse = "libpulse.so.0";
    private const int SampleS16Le = 3, StreamPlayback = 1, PeriodMs = 10;
    // About two AAC-ELD packets of server buffer keeps latency low and rides out scheduling delays.
    private const int TargetMs = 30;

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferAttributes
    {
        public uint MaxLength, TargetLength, PreBuffer, MinRequest, FragmentSize;
    }

    [LibraryImport(Simple, EntryPoint = "pa_simple_new", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SimpleNew(string? server, string name, int direction, string? device, string streamName,
        in SampleSpec spec, nint channelMap, in BufferAttributes attributes, out int error);

    [LibraryImport(Simple, EntryPoint = "pa_simple_write")]
    private static unsafe partial int SimpleWrite(nint stream, byte* data, nuint bytes, out int error);

    [LibraryImport(Simple, EntryPoint = "pa_simple_get_latency")]
    private static partial ulong SimpleLatency(nint stream, out int error);

    [LibraryImport(Simple, EntryPoint = "pa_simple_free")]
    private static partial void SimpleFree(nint stream);

    [LibraryImport(Pulse, EntryPoint = "pa_strerror")]
    private static partial nint StrError(int error);

    private readonly PcmPlaybackBuffer buffer;
    private readonly nint stream;
    private readonly int periodBytes;
    private readonly Thread thread;
    private volatile bool stopping, started;
    private Exception? renderError;

    public PulsePlayback(int sampleRate, int channels, bool recordQueueDepth)
    {
        buffer = new(sampleRate, channels, recordQueueDepth);
        periodBytes = sampleRate * PeriodMs / 1000 * channels * sizeof(short);
        int bytesPerMs = sampleRate / 1000 * channels * sizeof(short);
        var spec = new SampleSpec { Format = SampleS16Le, Rate = (uint)sampleRate, Channels = (byte)channels };
        var attributes = new BufferAttributes
        {
            MaxLength = uint.MaxValue,
            TargetLength = (uint)(TargetMs * bytesPerMs),
            PreBuffer = uint.MaxValue,
            MinRequest = (uint)periodBytes,
            FragmentSize = uint.MaxValue,
        };
        stream = SimpleNew(null, "OrchardScreen", StreamPlayback, null, Strings.AudioStream, spec, 0, attributes, out int error);
        if (stream == 0) throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.AudioOpenFailed, Describe(error)));
        thread = new Thread(Play) { IsBackground = true, Name = "OrchardScreen audio" };
    }

    public PcmPlaybackBuffer Buffer => buffer;
    public int DeviceLatencyMs => TargetMs;
    // The server decides the real period; the requested target is the closest equivalent of a low-latency mode.
    public bool LowLatency => true;
    public string? LowLatencyUnavailableReason => null;

    public double? EndpointMs
    {
        get
        {
            if (!started || stopping) return null;
            ulong microseconds = SimpleLatency(stream, out int error);
            return error == 0 && microseconds != ulong.MaxValue ? microseconds / 1000.0 : null;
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
            started = true;
            thread.Start();
        }
        return written;
    }

    private unsafe void Play()
    {
        var period = new byte[periodBytes];
        try
        {
            while (!stopping)
            {
                int read = buffer.Read(period);
                fixed (byte* data = period)
                    if (SimpleWrite(stream, data, (nuint)read, out int error) < 0)
                        throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.AudioWriteFailed, Describe(error)));
            }
        }
        catch (Exception error) { Volatile.Write(ref renderError, error); }
    }

    private static string Describe(int error) => Marshal.PtrToStringUTF8(StrError(error)) ?? $"error {error}";

    public void Dispose()
    {
        stopping = true;
        // A blocked write returns within one server period.
        if (started) thread.Join();
        SimpleFree(stream);
    }
}
