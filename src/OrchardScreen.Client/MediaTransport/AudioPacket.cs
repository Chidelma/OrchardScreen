namespace OrchardScreen.Client;

/// <summary>An authenticated PT 101 audio payload. Sequence and timestamp belong to this audio source.</summary>
public sealed record AudioPacket(uint Ssrc, ushort Sequence, uint RtpTimestamp, byte[] Payload, long Arrived, long Released);
