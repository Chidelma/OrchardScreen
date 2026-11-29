using System.Diagnostics;

namespace RfbDesk.Protocol;

internal readonly record struct OrderedRtpPacket(ReadOnlyMemory<byte> Data, long Arrived, bool GapBefore = false);

/// <summary>Orders authenticated packets by their extended SRTP index within each source.
/// Contiguous packets pass immediately. Only packets following a gap incur a wait.</summary>
internal sealed class RtpPacketOrder
{
    private const int ReplayWindow = 64, MaxSources = 16;
    internal static readonly long WaitTicks = Stopwatch.Frequency / 100;
    private readonly Dictionary<uint, Source> sources = [];
    private long nextDeadline = long.MaxValue;

    private sealed class Source(ulong first)
    {
        internal ulong Next = first;
        internal long LastArrival;
        internal readonly SortedList<ulong, OrderedRtpPacket> Waiting = [];
    }

    /// <summary>Consume output before the caller reuses the input buffer. Packets kept behind a gap own their bytes.</summary>
    internal void Add(uint ssrc, ulong index, ReadOnlyMemory<byte> data, long arrived, List<OrderedRtpPacket> output)
    {
        AdvanceTime(arrived, output);
        if (!sources.TryGetValue(ssrc, out var source))
        {
            if (sources.Count == MaxSources)
            {
                var oldest = sources.MinBy(entry => entry.Value.LastArrival);
                while (oldest.Value.Waiting.Count > 0) Drain(oldest.Value, output, gapBefore: true);
                sources.Remove(oldest.Key);
            }
            sources.Add(ssrc, source = new(index));
        }
        source.LastArrival = arrived;
        if (index < source.Next) return;
        if (index == source.Next)
        {
            output.Add(new(data, arrived));
            source.Next++;
            Drain(source, output, gapBefore: false);
            return;
        }

        if (!source.Waiting.ContainsKey(index)) source.Waiting.Add(index, new(data.ToArray(), arrived));
        nextDeadline = Math.Min(nextDeadline, arrived + WaitTicks);
        // Once the missing index falls outside SRTP's replay window it cannot be accepted.
        while (source.Waiting.Count > 0 && index >= source.Next + ReplayWindow)
            Drain(source, output, gapBefore: true);
    }

    internal void AdvanceTime(long now, List<OrderedRtpPacket> output)
    {
        if (now < nextDeadline) return;
        nextDeadline = long.MaxValue;
        foreach (var source in sources.Values)
        {
            while (source.Waiting.Count > 0)
            {
                long expires = long.MaxValue;
                foreach (var packet in source.Waiting.Values) expires = Math.Min(expires, packet.Arrived + WaitTicks);
                if (now < expires)
                {
                    nextDeadline = Math.Min(nextDeadline, expires);
                    break;
                }
                Drain(source, output, gapBefore: true);
            }
        }
    }

    private static void Drain(Source source, List<OrderedRtpPacket> output, bool gapBefore)
    {
        var waiting = source.Waiting;
        while (waiting.Count > 0)
        {
            ulong index = waiting.Keys[0];
            if (!gapBefore && index != source.Next) break;
            output.Add(waiting.Values[0] with { GapBefore = gapBefore });
            waiting.RemoveAt(0);
            source.Next = index + 1;
            gapBefore = false;
        }
    }

    internal void Clear()
    {
        sources.Clear();
        nextDeadline = long.MaxValue;
    }
}
