using System.Diagnostics;

namespace OrchardScreen.Client;

/// <summary>Receiver feedback for one Apple screen stream. All its strips share a 24 kHz
/// frame clock and one feedback SSRC. Called only by the video receive thread.</summary>
internal sealed class VideoRateFeedback(uint senderSsrc)
{
    internal const int ClockRate = 24000;
    private const double MaximumKbps = 60000; // The mode-7 video profile we offer.
    private readonly Dictionary<uint, PacketTrain> trains = [];
    private long received, wireTotal, echoArrived, echoPacketCount, lastArrival;
    private uint echoTimestamp;
    private double queueSeconds, deliveryFraction = 1, capacityKbps;
    private bool stable;
    internal long? LastSampleTimestamp { get; private set; }

    internal int RateKbps => (int)(capacityKbps * deliveryFraction / 8) * 8;
    internal int QueueDelayUnits => (int)Math.Min(ushort.MaxValue, Math.Round(queueSeconds * 8192));

    private sealed class PacketTrain
    {
        public uint Timestamp;
        public ulong LastIndex;
        public int Count;
        public long Started, StartBytes;
    }

    internal void Packet(uint source, uint timestamp, ulong index, long arrived, int wireBytes, bool marker)
    {
        // After a whole RR interval without RTP, timing no longer distinguishes a paused
        // screen clock from network delay. Keep capacity and reanchor to the new burst.
        bool freshClock = received == 0 || arrived - lastArrival >= Stopwatch.Frequency;
        lastArrival = arrived;
        int advance = unchecked((int)(timestamp - echoTimestamp));
        if (freshClock || advance > 0)
        {
            if (freshClock)
            {
                queueSeconds = 0;
                deliveryFraction = 1;
                trains.Clear();
            }
            else
            {
                double sentInterval = advance / (double)ClockRate;
                double arrivalInterval = (arrived - echoArrived) / (double)Stopwatch.Frequency;
                queueSeconds = Math.Max(0, queueSeconds + arrivalInterval - sentInterval);
                // When more than a frame has queued, burst speed alone overstates what is
                // being delivered on time. Restore the full estimate when the queue drains.
                if (queueSeconds <= sentInterval) deliveryFraction = 1;
                else if (arrivalInterval > sentInterval)
                    deliveryFraction = Math.Min(deliveryFraction, sentInterval / arrivalInterval);
            }
            echoArrived = arrived;
            echoTimestamp = timestamp;
            echoPacketCount = received;
        }
        received++;
        wireTotal += wireBytes;
        if (timestamp != echoTimestamp) return; // A late strip still counts as a received packet.

        if (!trains.TryGetValue(source, out var train))
            trains.Add(source, train = new());
        if (train.Count > 0 && index <= train.LastIndex) return;
        if (train.Count == 0 || train.Timestamp != timestamp || index != train.LastIndex + 1)
        {
            train.Timestamp = timestamp;
            train.Count = 0;
            train.Started = arrived;
            train.StartBytes = wireTotal; // First packet anchors time, exclude its bytes.
        }
        train.Count++;
        train.LastIndex = index;
        if (!marker || train.Count < 4 || arrived <= train.Started) return;

        LastSampleTimestamp = arrived;
        // Count the wire bytes of interleaved strips, too: they share the same link.
        // A static screen or a single datagram offers no packet-spacing measurement.
        double seconds = (arrived - train.Started) / (double)Stopwatch.Frequency;
        double sample = Math.Min(MaximumKbps, (wireTotal - train.StartBytes) * 8.0 / (1000 * seconds));
        stable = capacityKbps > 0 && (int)(sample / 8) == (int)(capacityKbps / 8);
        // Follow reductions immediately and increase gradually. Once within one
        // encodable rate step, finish the increase instead of rounding down forever.
        capacityKbps = capacityKbps == 0 || sample <= capacityKbps + 8
            ? sample : capacityKbps + (sample - capacityKbps) / 4;
    }

    internal byte[]? Build(long now)
    {
        if (received == 0) return null;
        var packet = new byte[32];
        Wire.Put32(packet, 0, 0x80cc0007); // RTCP APP, subtype zero, eight words.
        Wire.Put32(packet, 4, senderSsrc);
        "RCTL"u8.CopyTo(packet.AsSpan(8));
        Wire.Put32(packet, 12, 0x85000004); // Feedback-only video profile. Byte/audio counters stay zero.
        Wire.Put16(packet, 16, (int)(echoTimestamp >> 8) & 0xffff);
        double holdMs = (now - echoArrived) * 1000.0 / Stopwatch.Frequency;
        Wire.Put16(packet, 22, (int)Math.Clamp(holdMs, 0, ushort.MaxValue));
        Wire.Put16(packet, 24, (int)((long)(now * (1024.0 / Stopwatch.Frequency)) & 0xffff));
        Wire.Put16(packet, 26, QueueDelayUnits);
        Wire.Put16(packet, 28, (int)(echoPacketCount & 0xfff)); // Per-source loss is reported by RR.
        int rate = RateKbps;
        Wire.Put16(packet, 30, stable && deliveryFraction == 1 && rate > 0 ? rate | 1 : rate);
        return packet;
    }
}
