using System.Diagnostics;
using System.Threading.Channels;

namespace OrchardScreen.Client;

internal readonly record struct FragmentGap(uint Ssrc, ulong FirstMissing, ulong MarkerIndex);

internal readonly record struct VideoReceiveResult(int Generation, bool PictureLost, bool RequestRefresh,
    MediaEndReason? EndReason, FragmentGap? EarlyRefresh = null);

/// <summary>One shared decoding order across the strip sources. Callers serialize packet input
/// and decoder notifications so a picture can never be published across a broken reference chain.</summary>
internal sealed class HevcVideoReceiver(bool retry = false)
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
    private long? lastEarlyAttempt;
    private (FragmentGap Gap, long Sent)? earlyRefreshSent;
    private long answeredAt;
    private bool awaitingFirstCanvas, requireCanvas, hasVideoPackets, awaitingNewStream;
    private readonly HashSet<uint> retiredSources = [];
    internal (int Width, int Height)? CanvasSize { get; set; }
    internal static readonly TimeSpan FirstPictureDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecoveryDeadline = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan RetryCanvasDeadline = TimeSpan.FromSeconds(3.5);
    private long? firstRetryAnswer;
    internal TimeSpan? RetryCanvasRemaining(long now) => RetryStartupPending && firstRetryAnswer is long first
        ? RetryCanvasDeadline - Stopwatch.GetElapsedTime(first, now) : null;
    internal bool RetryStartupPending { get; private set; } = retry;

    internal int Generation { get; private set; }
    internal bool AwaitingNewStream => awaitingNewStream;
    internal int RecoveryAttempts { get; private set; }
    internal int CompletedRecoveries { get; private set; }
    internal long? RecoveryStarted { get; private set; }
    internal long AccessUnits { get; private set; }
    internal long Overflows { get; private set; }

    internal void Answered(long timestamp, uint? baseSsrc = null)
    {
        answeredAt = timestamp;
        if (RetryStartupPending) firstRetryAnswer ??= timestamp;
        Assembler.StartStream(baseSsrc);
        Order.Restart(baseSsrc, requireIdr: false);
    }

    internal void RequireInitialCanvas() => requireCanvas = awaitingFirstCanvas = true;

    internal void StartStream((int Width, int Height) canvasSize, bool reuseKeys)
    {
        if (!reuseKeys) retiredSources.Clear();
        else if (Assembler.BaseSsrc is uint oldBase)
            for (uint strip = 0; strip < 4; strip++) retiredSources.Add(unchecked(oldBase + strip));
        DiscardBuffers();
        Assembler.StartStream(null);
        Generation++;
        CanvasSize = canvasSize;
        waitingForIdr = awaitingNewStream = true;
        awaitingFirstCanvas = requireCanvas;
        hasVideoPackets = false;
        RecoveryStarted = lastRefresh = lastEarlyAttempt = null;
        earlyRefreshSent = null;
        restartDon = null;
    }

    internal bool AcceptsSource(uint source) => !retiredSources.Contains(source) &&
        (Assembler.BaseSsrc is not uint first || unchecked(source - first) < 4);

    // Called only after the protected FIR was successfully sent to the video peer.
    internal void EarlyRefreshSent(FragmentGap gap, long now) => earlyRefreshSent = (gap, now);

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
        StartRecoveryDeadline(now);
        waitingForIdr = true;
        restartDon = null;
        Assembler.Clear();
    }

    private void StartRecoveryDeadline(long now)
    {
        if (RecoveryStarted is not null) return;
        RecoveryAttempts++;
        RecoveryStarted = now;
    }

    internal void ConfirmCanvas(int generation)
    {
        if (generation != Generation) return;
        awaitingFirstCanvas = false;
        RetryStartupPending = false;
        if (RecoveryStarted is null || waitingForIdr) return;
        RecoveryStarted = null;
        lastRefresh = null;
        CompletedRecoveries++;
    }

    private bool RefreshDue(long now)
    {
        // FIR itself is UDP. Re-request at most once per receiver-report interval while
        // waiting for a decodable refresh and coverage of all visible strips.
        if (RecoveryStarted is null || lastRefresh is long sent && now - sent < Stopwatch.Frequency) return false;
        lastRefresh = now;
        return true;
    }

    internal VideoReceiveResult Receive(ReadOnlyMemory<byte> video, ulong index, long now, Channel<VideoAccessUnit> output)
    {
        if (RetryCanvasRemaining(now) <= TimeSpan.Zero)
            return new(Generation, false, false,
                hasVideoPackets ? MediaEndReason.RecoveryTimeout : MediaEndReason.FirstPictureTimeout);
        int previousGeneration = Generation;
        ulong? behindGap = null;
        uint source = 0;
        if (video.IsEmpty) packets.AdvanceTime(now, ready);
        else if (AcceptsSource(Wire.U32(video.Span, 8)))
        {
            hasVideoPackets = true;
            source = Wire.U32(video.Span, 8);
            behindGap = packets.Add(source, index, video, now, ready);
        }
        foreach (var packet in ready)
        {
            long losses = Depacketizer.Abandoned + Depacketizer.Orphans + Depacketizer.Malformed;
            Depacketizer.Push(packet.Data.Span, reassembled, packet.Arrived);
            if (packet.GapBefore || losses != Depacketizer.Abandoned + Depacketizer.Orphans + Depacketizer.Malformed)
            {
                // Reuse an early FIR only for a gap it covered. A late fragment may have
                // repaired that picture before an unrelated loss on this or another strip.
                if (RecoveryStarted is null && earlyRefreshSent is { } sent && packet.FirstMissing is ulong missing &&
                    missing >= sent.Gap.FirstMissing && missing < sent.Gap.MarkerIndex &&
                    Wire.U32(packet.Data.Span, 8) == sent.Gap.Ssrc)
                    lastRefresh = sent.Sent;
                earlyRefreshSent = null;
                LoseReference(now);
            }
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
        var result = CheckDeadlines(previousGeneration, now);
        // An early base IDR uses the same RTP sequence space: it stays behind this gap
        // until the late fragment repairs it or the orderer declares the loss.
        if (behindGap is ulong firstMissing && source == Assembler.BaseSsrc && RecoveryStarted is null &&
            result.EndReason is null && (lastEarlyAttempt is not long last || now - last >= Stopwatch.Frequency) &&
            Depacketizer.EndsOpenPicture(source, video.Span))
        {
            lastEarlyAttempt = now;
            return result with { RequestRefresh = true, EarlyRefresh = new(source, firstMissing, index) };
        }
        return result;
    }

    private VideoReceiveResult CheckDeadlines(int previousGeneration, long now)
    {
        MediaEndReason? end = null;
        if ((AccessUnits == 0 || awaitingFirstCanvas || awaitingNewStream) && RecoveryStarted is null &&
            Stopwatch.GetElapsedTime(answeredAt, now) > FirstPictureDeadline)
        {
            // A partial stream may still yield a full canvas after a refresh.
            if (hasVideoPackets)
            {
                if (awaitingNewStream) StartRecoveryDeadline(now);
                else RequestRecovery(previousGeneration, now);
            }
            else end = MediaEndReason.FirstPictureTimeout;
        }
        if (RecoveryStarted is long started && Stopwatch.GetElapsedTime(started, now) >= RecoveryDeadline)
            end = MediaEndReason.RecoveryTimeout;
        bool refresh = end != MediaEndReason.RecoveryTimeout && RefreshDue(now);
        return new(Generation, Generation != previousGeneration, refresh, end);
    }

    private void Publish(long now, Channel<VideoAccessUnit> output, long skippedBefore)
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
            if (awaitingNewStream && !Assembler.HasParameterSets) continue;
            if (waitingForIdr && restartDon != unit.Don)
            {
                bool anchor = awaitingNewStream ? unit.Irap : unit.Type is 19 or 20;
                if (!anchor || Assembler.BaseSsrc is uint source && unit.Ssrc != source)
                    continue;
                restartDon = unit.Don;
            }
            long incomplete = Assembler.Incomplete;
            var picture = Assembler.Add(unit, Generation, waitingForIdr, CanvasSize);
            if (incomplete != Assembler.Incomplete)
            {
                LoseReference(now);
                break;
            }
            if (picture is null) continue;
            if (waitingForIdr)
            {
                if (!picture.Irap || picture.Strip != 0) continue;
                waitingForIdr = awaitingNewStream = false;
            }
            if (!output.Writer.TryWrite(picture))
            {
                Overflows++;
                LoseReference(now);
                // Publication is serialized. Everything still queued belongs to an older generation.
                while (output.Reader.TryRead(out _)) { }
                break;
            }
            AccessUnits++;
            if (!requireCanvas) RetryStartupPending = false;
        }
        ordered.Clear();
    }
}
