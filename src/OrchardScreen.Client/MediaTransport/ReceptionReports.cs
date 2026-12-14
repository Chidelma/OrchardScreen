using System.Diagnostics;

namespace OrchardScreen.Client;

/// <summary>RFC 3550 receiver statistics for the Mac's RTP sources, and the compound RTCP packet that
/// reports them: one Receiver Report with a block per source, then an SDES CNAME. LSR and DLSR come from
/// the Mac's Sender Reports, which lets the Mac measure the round-trip time (§6.4.1). Use on one thread.</summary>
internal sealed class ReceptionReports(uint ssrc, string cname, int clockRate)
{
    private const int MaxBlocks = 31;
    private readonly Dictionary<uint, Source> sources = [];
    private readonly byte[] name = System.Text.Encoding.UTF8.GetBytes(cname);
    private long priorReceived, priorExpected;
    internal long ReceivedBytes { get; private set; }
    internal long ReorderedPackets { get; private set; }
    internal long? LastPacketTimestamp { get; private set; }

    private sealed class Source(ulong index)
    {
        internal ulong First = index, Highest = index;
        internal long Expected => (long)(Highest - First) + 1;
        internal long Received, ExpectedPrior, ReceivedPrior;
        internal double Jitter;
        internal long Transit;
        internal bool HasTransit;
        internal uint LastSenderReport;
        internal long SenderReportArrived;
    }

    internal uint Ssrc { get; private set; } = ssrc;

    internal void StartStream(uint sender)
    {
        // The next wire report describes only the new sources. UI counters span the TCP session.
        var previous = Totals();
        (priorReceived, priorExpected) = (previous.Received, previous.Expected);
        Ssrc = sender;
        sources.Clear();
    }

    /// <summary>One accepted RTP packet: its SRTP index (ROC || seq), RTP timestamp and arrival in Stopwatch ticks.</summary>
    internal void Packet(uint source, ulong index, uint timestamp, long arrived, int wireBytes)
    {
        if (!sources.TryGetValue(source, out var state))
        {
            if (sources.Count >= MaxBlocks) return;
            sources[source] = state = new(index);
        }
        ReceivedBytes += wireBytes;
        LastPacketTimestamp = arrived;
        if (index < state.Highest) ReorderedPackets++;
        state.Received++;
        if (index > state.Highest) state.Highest = index;
        if (index < state.First) state.First = index;
        // A.8: transit time in RTP clock units; its variation is the interarrival jitter.
        long transit = (long)(arrived * (double)clockRate / Stopwatch.Frequency) - timestamp;
        if (state.HasTransit)
        {
            double d = Math.Abs((double)(int)(transit - state.Transit));
            state.Jitter += (d - state.Jitter) / 16;
        }
        (state.Transit, state.HasTransit) = (transit, true);
    }

    internal (long Received, long Expected, double? MaxJitterMs) Totals()
    {
        long received = priorReceived, expected = priorExpected;
        double? maxJitter = null;
        foreach (var source in sources.Values)
        {
            received += source.Received;
            expected += source.Expected;
            if (source.Received >= 2)
                maxJitter = Math.Max(maxJitter.GetValueOrDefault(), source.Jitter);
        }
        return (received, expected, maxJitter * 1000 / clockRate);
    }

    /// <summary>Records the Sender Reports in a decrypted compound packet from the Mac.</summary>
    internal void Compound(ReadOnlySpan<byte> compound, long arrived)
    {
        while (compound.Length >= 4)
        {
            int length = 4 * (Wire.U16(compound, 2) + 1);
            if (compound[0] >> 6 != 2 || length > compound.Length) return;
            if (compound[1] == 200 && length >= 28 && sources.TryGetValue(Wire.U32(compound, 4), out var state))
            {
                // The middle 32 bits of the 64-bit NTP timestamp.
                state.LastSenderReport = (uint)(Wire.U16(compound, 10) << 16 | Wire.U16(compound, 12));
                state.SenderReportArrived = arrived;
            }
            compound = compound[length..];
        }
    }

    /// <summary>RR followed by SDES, as one plaintext compound packet.</summary>
    internal byte[] Build(long now)
    {
        int rr = 8 + 24 * sources.Count;
        int sdes = 4 + (4 + 2 + name.Length + 1 + 3) / 4 * 4; // chunk: SSRC, CNAME item, END, padding
        var packet = new byte[rr + sdes];
        packet[0] = (byte)(0x80 | sources.Count);
        packet[1] = 201;
        Wire.Put16(packet, 2, rr / 4 - 1);
        Wire.Put32(packet, 4, Ssrc);
        int p = 8;
        foreach (var (source, s) in sources)
        {
            long expected = s.Expected;
            long lost = expected - s.Received;
            long expectedInterval = expected - s.ExpectedPrior, receivedInterval = s.Received - s.ReceivedPrior;
            (s.ExpectedPrior, s.ReceivedPrior) = (expected, s.Received);
            long lostInterval = expectedInterval - receivedInterval;
            int fraction = expectedInterval <= 0 || lostInterval <= 0 ? 0 : (int)((lostInterval << 8) / expectedInterval);
            Wire.Put32(packet, p, source);
            packet[p + 4] = (byte)Math.Min(fraction, 255);
            int cumulative = (int)Math.Clamp(lost, -0x800000, 0x7fffff);
            packet[p + 5] = (byte)(cumulative >> 16);
            packet[p + 6] = (byte)(cumulative >> 8);
            packet[p + 7] = (byte)cumulative;
            Wire.Put32(packet, p + 8, (uint)s.Highest); // extended highest sequence number: ROC || seq
            Wire.Put32(packet, p + 12, (uint)s.Jitter);
            Wire.Put32(packet, p + 16, s.LastSenderReport);
            uint delay = s.SenderReportArrived == 0 ? 0
                : (uint)Math.Min(uint.MaxValue, (now - s.SenderReportArrived) * 65536.0 / Stopwatch.Frequency);
            Wire.Put32(packet, p + 20, delay);
            p += 24;
        }
        packet[p] = 0x81;
        packet[p + 1] = 202;
        Wire.Put16(packet, p + 2, sdes / 4 - 1);
        Wire.Put32(packet, p + 4, Ssrc);
        packet[p + 8] = 1; // CNAME
        packet[p + 9] = (byte)name.Length;
        name.CopyTo(packet, p + 10);
        return packet; // The END item and padding are the zeros left after the name.
    }
}
