using System.Text.Json.Serialization;

namespace OrchardScreen.Diagnostics;

internal sealed record SessionMetricRow(int Schema, Guid SessionId, DateTimeOffset Utc, double ElapsedMs,
    double IntervalMs, bool Final, string Path, string? MediaState, string? MediaEndReason, double? TcpRttMs,
    double? VideoMbps, long? RtpBytes, long? ReceivedPackets, long? ExpectedPackets, long? MissingPackets,
    long? ReorderedPackets, double? MaxJitterMs, long? RtcpReceived, long? RtcpSent, long? PictureAcksSent,
    int? ReportedRateKbps, double? ReportedQueueMs, double? LastVideoPacketAgeMs, double? RateSampleAgeMs,
    long? AuthFailures, int DecodedStrips, double? PacketToDecodedP95Ms, int PresentedStrips,
    double? PacketToPresentP95Ms, int RfbPaintedUpdates, long RfbUpdateBytes, double? RfbUpdateMbps,
    double? RfbRequestToFirstByteP95Ms, int? BackingWidth = null, int? BackingHeight = null, Guid? BuildId = null,
    int? RecoveryAttempts = null, int? CompletedRecoveries = null, long? RefreshRequestsSent = null,
    int? HevcPresentedFrames = null, int? LastHevcCanvasWidth = null, int? LastHevcCanvasHeight = null,
    int? InputWidth = null, int? InputHeight = null, int? AudioReceiveErrors = null,
    int? AudioSocketReopens = null, int? LastAudioSocketError = null, long? VideoOverflows = null,
    string? DecoderBackend = null, string? DecoderFallbackReason = null,
    long? AudioGapPackets = null, long? AudioLatePackets = null, long? AudioQueueDrops = null,
    long? AudioDecodeFailures = null, long? AudioUnderruns = null, double? AudioConcealedMs = null,
    long? AudioCatchUpCuts = null, double? AudioCutMs = null, double? AudioReorderWaitP95Ms = null,
    double? AudioPacketToQueueP95Ms = null, double? AudioBufferedMedianMs = null, double? AudioBufferedP95Ms = null,
    double? AudioEndpointMs = null, int? AudioDeviceLatencyMs = null, bool? AudioLowLatency = null,
    double? AudioOverflowMs = null);

[JsonSerializable(typeof(SessionMetricRow))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class SessionMetricJson : JsonSerializerContext;
