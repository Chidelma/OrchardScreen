using System.Diagnostics;
using System.Threading.Channels;

namespace RfbDesk.Protocol;

/// <summary>One shared decoding order across the strip sources. Callers serialize packet input
/// and decoder notifications so a picture can never be published across a broken reference chain.</summary>
internal sealed class HevcVideoReceiver
{
    private readonly RtpPacketOrder packets = new();
    internal readonly HevcDepacketizer Depacketizer = new();
    internal readonly DonOrder Order = new();
    internal readonly AccessUnitAssembler Assembler = new();
    private readonly List<OrderedRtpPacket> ready = [];
    private readonly List<NalUnit> reassembled = [], ordered = [];
    private bool waitingForIdr;
    private ushort? restartDon;
    private long? lastRefresh;

    internal int Generation { get; private set; }
    internal int CompletedRecoveries { get; private set; }
    internal long? RecoveryStarted { get; private set; }
    internal long AccessUnits { get; private set; }
    internal long Overflows { get; private set; }
    internal bool HasVideoPackets { get; private set; }

    internal void DiscardBuffers()
    {
        packets.Clear();
        Depacketizer.DiscardFragments();
        Order.WaitForIdr(Assembler.BaseSsrc);
        Assembler.Clear();
        ready.Clear();
        reassembled.Clear();
        ordered.Clear();
    }

    internal void RequestRecovery(int generation, long now)
    {
        if (generation == Generation && !waitingForIdr) LoseReference(now);
    }

    private void LoseReference(long now)
    {
        Order.WaitForIdr(Assembler.BaseSsrc);
        ResetDecoder(now);
    }

    private void ResetDecoder(long now)
    {
        if (!waitingForIdr) Generation++;
        RecoveryStarted ??= now;
        waitingForIdr = true;
        restartDon = null;
        Assembler.Clear();
    }

    internal void ConfirmRecovery(int generation)
    {
        if (RecoveryStarted is null || generation != Generation || waitingForIdr) return;
        RecoveryStarted = null;
        lastRefresh = null;
        CompletedRecoveries++;
    }

    internal bool RefreshDue(long now)
    {
        // FIR itself is UDP. Re-request at most once per receiver-report interval while
        // waiting for a decodable refresh and coverage of all visible strips.
        if (RecoveryStarted is null || lastRefresh is long sent && now - sent < Stopwatch.Frequency) return false;
        lastRefresh = now;
        return true;
    }

    internal void Receive(ReadOnlyMemory<byte> video, ulong index, long now, ChannelWriter<VideoAccessUnit> output)
    {
        if (video.IsEmpty) packets.AdvanceTime(now, ready);
        else
        {
            HasVideoPackets = true;
            packets.Add(Wire.U32(video.Span, 8), index, video, now, ready);
        }
        foreach (var packet in ready)
        {
            long losses = Depacketizer.Abandoned + Depacketizer.Orphans + Depacketizer.Malformed;
            Depacketizer.Push(packet.Data.Span, reassembled, packet.Arrived);
            if (packet.GapBefore || losses != Depacketizer.Abandoned + Depacketizer.Orphans + Depacketizer.Malformed)
                LoseReference(now);
            foreach (var unit in reassembled)
            {
                Assembler.RememberParameterSet(unit);
                long skipped = Order.Skipped;
                Order.Add(unit, ordered);
                Publish(now, output, skipped);
            }
            reassembled.Clear();
        }
        ready.Clear();
        long before = Order.Skipped;
        Order.AdvanceTime(now, ordered);
        Publish(now, output, before);
    }

    private void Publish(long now, ChannelWriter<VideoAccessUnit> output, long skippedBefore)
    {
        int first = 0;
        if (skippedBefore != Order.Skipped)
        {
            // The orderer already advanced across the gap. Its contiguous tail can
            // contain a complete refresh IDR, with more pictures still waiting.
            first = Order.LastGapOffset;
            ResetDecoder(now);
        }
        for (int i = first; i < ordered.Count; i++)
        {
            var unit = ordered[i];
            if (waitingForIdr && restartDon != unit.Don)
            {
                if (unit.Type is not (19 or 20) || Assembler.BaseSsrc is uint source && unit.Ssrc != source)
                    continue;
                restartDon = unit.Don;
            }
            long incomplete = Assembler.Incomplete;
            var picture = Assembler.Add(unit, Generation, waitingForIdr);
            if (incomplete != Assembler.Incomplete)
            {
                LoseReference(now);
                break;
            }
            if (picture is null) continue;
            if (waitingForIdr)
            {
                if (!picture.Irap || picture.Strip != 0) continue;
                waitingForIdr = false;
            }
            if (!output.TryWrite(picture)) { Overflows++; break; }
            AccessUnits++;
        }
        ordered.Clear();
    }
}
