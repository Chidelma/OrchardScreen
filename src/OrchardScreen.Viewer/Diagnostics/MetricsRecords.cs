using System.Text.Json.Serialization;

namespace OrchardScreen.Viewer.Diagnostics;

internal enum PresentationPath
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("hevc")] Hevc,
    [JsonStringEnumMemberName("rfb")] Rfb
}

internal sealed record MetricsMeta(int Schema, Guid SessionId, DateTimeOffset Utc, string AppVersion,
    Guid BuildId, string Os, string? GpuAdapter = null)
{
    [JsonPropertyOrder(-1)] public string Kind => "meta";
}

internal sealed record MetricsSample(DateTimeOffset Utc, double ElapsedMs, double IntervalMs, PresentationPath Path,
    bool? Final = null, double? TcpRttMs = null, DisplayMetrics? Display = null, MediaMetrics? Media = null,
    VideoMetrics? Video = null, AudioMetrics? Audio = null, RfbMetrics? Rfb = null, InputMetrics? Input = null)
{
    [JsonPropertyOrder(-1)] public string Kind => "sample";
}

internal sealed record MetricSize(int Width, int Height);
internal sealed record DisplayMetrics(MetricSize? Backing = null, MetricSize? Input = null, MetricSize? HevcCanvas = null);
internal sealed record MediaMetrics(string State, string? EndReason = null);
internal sealed record VideoMetrics(DecoderMetrics? Decoder = null, VideoInterval? Interval = null,
    VideoTotals? Totals = null, VideoLink? Link = null);
internal sealed record DecoderMetrics(string Backend, string? FallbackReason = null);
internal sealed record VideoInterval(int DecodedStrips, int PresentedStrips, int? PresentedFrames = null,
    double? Mbps = null, double? DecodeP95Ms = null, double? PresentP95Ms = null);
internal sealed record VideoTotals(long RtcpReceived, long RtcpSent, long PictureAcksSent, long AuthFailures,
    long QueueOverflows, int RecoveryAttempts, int CompletedRecoveries, long RefreshRequestsSent,
    long? RtpBytes = null, long? ReceivedPackets = null, long? ExpectedPackets = null, long? MissingPackets = null,
    long? ReorderedPackets = null);
internal sealed record VideoLink(double? MaxJitterMs = null, int? ReportedRateKbps = null, double? ReportedQueueMs = null,
    double? LastPacketAgeMs = null, double? RateSampleAgeMs = null);

internal sealed record AudioMetrics(AudioDevice? Device = null, AudioInterval? Interval = null, AudioTotals? Totals = null);
internal sealed record AudioDevice(int StreamLatencyMs, bool LowLatency, string? LowLatencyUnavailableReason = null,
    double? EndpointMs = null);
internal sealed record AudioInterval(double? ReorderWaitP95Ms = null, double? PacketToQueueP95Ms = null,
    double? BufferedP50Ms = null, double? BufferedP95Ms = null);
internal sealed record AudioTotals(long? GapPackets = null, long? LatePackets = null, long? QueueDrops = null,
    long? DecodeFailures = null, long? Underruns = null, double? ConcealedMs = null, long? CatchUpCuts = null,
    double? CutMs = null, double? OverflowMs = null, int? ReceiveErrors = null, int? SocketReopens = null,
    int? LastSocketError = null);
internal sealed record RfbMetrics(int PaintedUpdates, long Bytes, double Mbps, double? RequestToFirstByteP95Ms = null);
internal sealed record InputMetrics(WheelMetrics Wheel);
internal sealed record WheelMetrics(WheelCounts? Mouse = null, WheelCounts? Touchpad = null);
internal readonly record struct WheelCounts(int Events, int HorizontalEvents, long HorizontalDelta, int Steps);

[JsonSerializable(typeof(MetricsMeta))]
[JsonSerializable(typeof(MetricsSample))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
internal sealed partial class MetricsJson : JsonSerializerContext;
