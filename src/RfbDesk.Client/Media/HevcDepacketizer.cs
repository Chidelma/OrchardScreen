using System.Diagnostics;

namespace RfbDesk.Client;

/// <summary>One HEVC NAL unit with its Annex B start code and the decoding-order number its packet carried.
/// Last is set on the final unit of a picture: the one completed by a packet with the RTP marker bit.</summary>
internal readonly record struct NalUnit(uint Ssrc, uint Timestamp, ushort Don, byte[] AnnexB, bool Last = false, long ArrivedTimestamp = 0)
{
    internal static ReadOnlySpan<byte> StartCode => [0, 0, 0, 1];
    internal bool Irap => Type is >= 16 and <= 21;
    internal int Type => (AnnexB[StartCode.Length] >> 1) & 0x3f;
}

/// <summary>Turns decrypted video RTP (§10.6) into NAL units. Every structure carries a DONL: a single
/// NAL unit is header, DONL, payload; an aggregation packet (type 48) is header, one DONL, then
/// u16-sized units; a fragmentation unit (type 49) is header, FU header, then a DONL in every fragment.
/// The live Mac numbers pictures, not NAL units: a VPS/SPS/PPS aggregation packet and the slice after it
/// share one DON. Fragments are reassembled per SSRC; a sequence gap, an unparseable packet or an
/// oversized unit abandons the unit being reassembled. Supply packets in sequence order per SSRC.</summary>
internal sealed class HevcDepacketizer
{
    private const int Aggregation = 48, Fragment = 49, MaxUnit = 8 << 20;
    private readonly Dictionary<uint, Reassembly> fragments = [];
    // Keep one scratch buffer across finished pictures. Interleaved sources own their active buffers.
    private MemoryStream? spare;

    internal void DiscardFragments()
    {
        fragments.Clear();
        spare = null;
    }

    /// <summary>Units abandoned partway through reassembly.</summary>
    internal long Abandoned { get; private set; }
    /// <summary>Fragments discarded because their unit's start fragment was missing.</summary>
    internal long Orphans { get; private set; }
    /// <summary>Aggregation packets with a malformed unit size.</summary>
    internal long Malformed { get; private set; }

    private sealed class Reassembly
    {
        internal ushort NextSeq;
        internal ushort Don;
        internal uint Timestamp;
        internal long LastArrival;
        internal MemoryStream? Unit;
    }

    private static bool TryPayload(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        int header = SrtpReceiver.RtpHeaderLength(packet);
        if (header < 0) return false;
        int end = packet.Length;
        if ((packet[0] & 0x20) != 0)
        {
            int padding = packet[^1];
            if (padding == 0 || header + padding > end) return false;
            end -= padding;
        }
        payload = packet[header..end];
        return true;
    }

    internal bool EndsOpenPicture(uint ssrc, ReadOnlySpan<byte> packet) =>
        (packet[1] & 0x80) != 0 && fragments.TryGetValue(ssrc, out var state) && state.Unit is not null &&
        state.Timestamp == Wire.U32(packet, 4) && TryPayload(packet, out var payload) && payload.Length >= 6 &&
        ((payload[0] >> 1) & 63) == Fragment && (payload[2] & 0xe0) == 0x40 && Wire.U16(payload, 3) == state.Don;

    internal void Push(ReadOnlySpan<byte> packet, List<NalUnit> output, long arrived = 0)
    {
        if (!TryPayload(packet, out var payload)) return;
        uint ssrc = Wire.U32(packet, 8), timestamp = Wire.U32(packet, 4);
        ushort seq = Wire.U16(packet, 2);
        bool marker = (packet[1] & 0x80) != 0;
        if (!fragments.TryGetValue(ssrc, out var state)) fragments[ssrc] = state = new() { NextSeq = seq };
        if (state.Unit is not null && seq != state.NextSeq) Abandon(state);
        state.NextSeq = (ushort)(seq + 1);
        int type = payload.Length < 4 ? -1 : (payload[0] >> 1) & 0x3f;
        if (state.Unit is not null && (type != Fragment || payload.Length < 6)) Abandon(state);
        if (type < 0) return;
        switch (type)
        {
            case Aggregation:
                ushort don = Wire.U16(payload, 2);
                for (var units = payload[4..]; units.Length >= 2;)
                {
                    int size = Wire.U16(units);
                    if (size < 2 || 2 + size > units.Length) { Malformed++; break; }
                    units = units[2..];
                    output.Add(new(ssrc, timestamp, don, [.. NalUnit.StartCode, .. units[..size]], marker && units.Length == size, arrived));
                    units = units[size..];
                }
                break;
            case Fragment:
                if (payload.Length < 6) return;
                byte fu = payload[2];
                ushort fragmentDon = Wire.U16(payload, 3);
                var data = payload[5..];
                if ((fu & 0x80) != 0)
                {
                    if (state.Unit is not null) Abandon(state);
                    state.Unit = spare ?? new();
                    spare = null;
                    state.Unit.Write(NalUnit.StartCode);
                    state.Unit.WriteByte((byte)((payload[0] & 0x81) | ((fu & 0x3f) << 1)));
                    state.Unit.WriteByte(payload[1]);
                    state.Don = fragmentDon;
                    state.Timestamp = timestamp;
                    state.LastArrival = arrived;
                }
                else if (state.Unit is null || fragmentDon != state.Don)
                {
                    // A middle or end fragment whose start was lost.
                    if (state.Unit is not null) Abandon(state);
                    Orphans++;
                    return;
                }
                if (state.Unit.Length + data.Length > MaxUnit + NalUnit.StartCode.Length)
                {
                    Abandon(state);
                    return;
                }
                state.Unit.Write(data);
                state.LastArrival = Math.Max(state.LastArrival, arrived);
                if ((fu & 0x40) != 0)
                {
                    output.Add(new(ssrc, timestamp, state.Don, state.Unit.ToArray(), marker, state.LastArrival));
                    state.Unit.SetLength(0);
                    spare = state.Unit;
                    state.Unit = null;
                }
                break;
            default:
                output.Add(new(ssrc, timestamp, Wire.U16(payload, 2), [.. NalUnit.StartCode, payload[0], payload[1], .. payload[4..]], marker, arrived));
                break;
        }
    }

    private void Abandon(Reassembly state)
    {
        state.Unit = null;
        Abandoned++;
    }
}

/// <summary>Merges NAL units from all tile SSRCs into one decoding order (§10.7). Each picture has its own
/// 16-bit DON, and its units arrive in order on one SSRC. Nothing passes before the first IRAP picture
/// (the session's IDR): its DON is the starting point, and earlier pictures are late. From there a
/// picture's units pass through as they come; the next picture's wait until the current one has its Last
/// unit. If the window fills or a later picture waits over 20 ms, incomplete and missing pictures are skipped.
/// Units of a picture already passed are late.</summary>
internal sealed class DonOrder(int window = 32)
{
    private const int MaxPending = 4096;
    // Keys are DONs unwrapped past 16 bits.
    private readonly SortedDictionary<long, List<NalUnit>> waiting = [];
    private readonly Queue<NalUnit> pending = [];
    private long current = -1;
    private bool complete = true;
    private bool requireIdr;
    private uint? idrSource;

    internal long Skipped { get; private set; }
    internal long Late { get; private set; }
    // First NAL following the most recent Skip in the caller's output list.
    internal int LastGapOffset { get; private set; }

    internal void WaitForIdr(uint? source)
    {
        waiting.Clear();
        pending.Clear();
        current = -1;
        complete = true;
        requireIdr = true;
        idrSource = source;
    }

    internal void Add(NalUnit unit, List<NalUnit> output)
    {
        AdvanceTime(unit.ArrivedTimestamp, output);
        if (current < 0)
        {
            bool anchor = requireIdr ? unit.Type is 19 or 20 && (idrSource is null || unit.Ssrc == idrSource) : unit.Irap;
            if (!anchor)
            {
                pending.Enqueue(unit);
                if (pending.Count > MaxPending) { pending.Dequeue(); Late++; }
                return;
            }
            current = unit.Don + 0x10000L - 1;
            // Establish the IRAP before later buffered pictures can fill the skip window.
            foreach (var early in pending)
                if (early.Don == unit.Don) Place(early, output);
            Place(unit, output);
            while (pending.TryDequeue(out var early))
                if (early.Don != unit.Don) Place(early, output);
            return;
        }
        Place(unit, output);
    }

    internal void AdvanceTime(long now, List<NalUnit> output)
    {
        while (waiting.Count > 0 && WaitExpired(now)) Skip(output);
    }

    private bool WaitExpired(long now)
    {
        foreach (var picture in waiting.Values)
            if (now - picture[0].ArrivedTimestamp > Stopwatch.Frequency / 50) return true;
        return false;
    }

    /// <summary>Ends the stream: passes every waiting picture in order, counting the gaps as skipped.</summary>
    internal void Flush(List<NalUnit> output)
    {
        Late += pending.Count;
        pending.Clear();
        while (waiting.Count > 0) Skip(output);
    }

    private void Place(NalUnit unit, List<NalUnit> output)
    {
        long don = current + (short)(ushort)(unit.Don - (ushort)current);
        if (don < current || (don == current && complete)) { Late++; return; }
        if (don == current) Emit(unit, output);
        else if (waiting.TryGetValue(don, out var units)) units.Add(unit);
        else waiting[don] = [unit];
        Drain(output);
        while (waiting.Count > window) Skip(output);
    }

    private void Skip(List<NalUnit> output)
    {
        long first = waiting.Keys.First();
        LastGapOffset = output.Count;
        Skipped += first - current - (complete ? 1 : 0);
        current = first - 1;
        complete = true;
        Drain(output);
    }

    private void Emit(NalUnit unit, List<NalUnit> output)
    {
        output.Add(unit);
        if (unit.Last) complete = true;
    }

    private void Drain(List<NalUnit> output)
    {
        while (complete && waiting.Remove(current + 1, out var units))
        {
            current++;
            complete = false;
            foreach (var unit in units) Emit(unit, output);
        }
    }
}
