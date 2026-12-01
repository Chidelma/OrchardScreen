namespace OrchardScreen.Client;

/// <summary>Receiver totals for the RTP sources tracked on the video port. Bytes include the
/// RTP header and SRTP tag. Expected counts the sequence range of each source independently.
/// A late packet can reduce MissingPackets. MaxJitterMs is the highest RFC 3550 jitter among
/// sources with two or more arrivals. Both timestamps use Stopwatch ticks.</summary>
public readonly record struct MediaTransportStats(
    long VideoRtpBytes, long ReceivedPackets, long ExpectedPackets, long ReorderedPackets,
    double? MaxJitterMs, long? LastVideoPacketTimestamp,
    long RtcpReceived, long RtcpSent, long PictureAcksSent,
    int? ReportedRateKbps, double? ReportedQueueMs, long? LastRateSampleTimestamp,
    int RecoveryAttempts = 0, int CompletedRecoveries = 0, long RefreshRequestsSent = 0)
{
    public long MissingPackets => ExpectedPackets - ReceivedPackets;
}

public enum MediaEndReason
{
    NoPorts, BindFailed, NegotiationTimeout, FirstPictureTimeout, ChannelFull, ReceiveFailed,
    PictureLost, DecodeFailed, DecoderUnavailable, PictureSizeChanged, GraphicsDeviceReset,
    Stopped, Disposed, RecoveryTimeout
}
