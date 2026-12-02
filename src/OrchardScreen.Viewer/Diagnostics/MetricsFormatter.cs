using System.Globalization;

namespace OrchardScreen.Viewer.Diagnostics;

internal static class MetricsFormatter
{
    internal static void WriteReport(string path, TextWriter output, string? prefix, int last, bool timeline)
    {
        var result = MetricsReader.Read(path);
        var sessions = result.Sessions.Where(s => prefix is null ||
            s.Meta.SessionId.ToString("N").StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).TakeLast(last).ToArray();
        foreach (var session in sessions) output.Write(Format(session, timeline));
        if (sessions.Length == 0) output.WriteLine("No session samples.");
        if (result.Skipped > 0) output.WriteLine($"Skipped {result.Skipped} invalid or unsupported line(s).");
    }

    internal static string Format(MetricsSummary session, bool timeline = false)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var meta = session.Meta;
        var rows = session.Samples;
        void Line(FormattableString value) => output.WriteLine(value.ToString(CultureInfo.InvariantCulture));
        Line($"Session {meta.SessionId:N}  {(session.Complete ? "complete" : "incomplete")}");
        Line($"  Viewer {meta.AppVersion}  build {meta.BuildId:N}  {meta.Os}");
        if (meta.GpuAdapter is { } adapter) Line($"  GPU adapter: {adapter}");
        if (rows.Count == 0)
        {
            Line($"  Started {session.Started:u}  (no retained samples)");
            return output.ToString();
        }
        var last = session.Last;
        Line($"  {session.Started:u} to {last.Utc:u}  ({last.ElapsedMs / 1000:F3} s)");
        if (session.MissingStart) output.WriteLine("  Earlier segments removed by rotation.");
        void Size(string label, MetricSize? size)
        {
            if (size is not null) Line($"  {label} {size.Width}x{size.Height}");
        }
        Size("Remote framebuffer", last.Display?.Backing);
        Size("Pointer coordinate space", last.Display?.Input);
        Size("Last presented HEVC canvas", last.Display?.HevcCanvas);
        if (last.Video?.Decoder is { } decoder)
            Line($"  HEVC decoder: {decoder.Backend}{(decoder.FallbackReason is { } reason ? $" ({reason})" : "")}");
        Line($"  Last presented path across retained intervals: HEVC {session.Duration(PresentationPath.Hevc):F1}s, RFB {session.Duration(PresentationPath.Rfb):F1}s, no presentation yet {session.Duration(PresentationPath.None):F1}s");
        if (session.Percentile(s => s.TcpRttMs, 50) is double rtt)
            Line($"  TCP RTT: p50 {rtt:F2} ms, p95 {session.Percentile(s => s.TcpRttMs, 95):F2} ms ({rows.Count(s => s.TcpRttMs.HasValue)} samples)");
        if (last.Video?.Totals is { } v)
        {
            if (v.ExpectedPackets > 0)
                Line($"  HEVC SRTP: peak {rows.Max(s => s.Video?.Interval?.Mbps):F2} Mbit/s, latest gaps {v.MissingPackets}/{v.ExpectedPackets} ({100.0 * v.MissingPackets / v.ExpectedPackets:F3}%), reordered {v.ReorderedPackets}");
            if (v.RecoveryAttempts + v.RefreshRequestsSent + v.QueueOverflows > 0)
                Line($"  HEVC recovery: {v.CompletedRecoveries}/{v.RecoveryAttempts} completed, {v.RefreshRequestsSent} keyframe requests sent, {v.QueueOverflows} queue overflows");
            if (v.AuthFailures > 0) Line($"  Video auth failures: {v.AuthFailures}");
        }
        if (rows.Max(s => s.Video?.Link?.MaxJitterMs) is double jitter) Line($"  Max jitter {jitter:F2} ms");
        if (rows.Where(s => s.Final != true).Max(MetricsSummary.Fps) is double fps)
            Line($"  Peak HEVC presentation rate {fps:F2} frames/s across complete intervals");
        void Slowest(string label, Func<MetricsSample, double?> measure)
        {
            if (session.Slowest(measure) is { } slow) Line($"  Highest {label} interval p95: {measure(slow):F2} ms at {slow.Utc:u}");
        }
        Slowest("HEVC decode", s => s.Video?.Interval?.DecodeP95Ms);
        Slowest("HEVC present", s => s.Video?.Interval?.PresentP95Ms);
        WriteAudio(session, output);
        long painted = rows.Sum(s => (long)(s.Rfb?.PaintedUpdates ?? 0));
        if (painted > 0) Line($"  RFB: {painted} painted updates, peak {rows.Max(s => s.Rfb?.Mbps):F2} Mbit/s");
        Slowest("RFB request to first byte", s => s.Rfb?.RequestToFirstByteP95Ms);
        foreach (bool touchpad in new[] { false, true })
        {
            var c = session.Wheel(touchpad);
            if (c.Events > 0) Line($"  Wheel {(touchpad ? "Touchpad" : "Mouse")}: {c.Events} events, {c.HorizontalEvents} horizontal, horizontal delta {c.HorizontalDelta}, {c.Steps} steps");
        }
        if (last.Media?.EndReason is { } end) Line($"  Media ended: {end}");
        if (timeline) WriteTimeline(rows, output);
        return output.ToString();
    }

    private static void WriteAudio(MetricsSummary session, TextWriter output)
    {
        if (!session.Samples.Any(s => s.Audio is not null)) return;
        void Line(string label, params (double? Value, string Unit)[] parts)
        {
            var values = parts.Where(p => p.Value.HasValue)
                .Select(p => FormattableString.Invariant($"{p.Value:0.###} {p.Unit}")).ToArray();
            if (values.Length > 0) output.WriteLine($"  {label}: {string.Join(", ", values)}");
        }
        if (session.Last.Audio?.Totals is { } a)
        {
            Line("Audio losses", (a.GapPackets, "gap packets"), (a.LatePackets, "late"), (a.QueueDrops, "queue drops"),
                (a.DecodeFailures, "decode failures"), (a.OverflowMs, "ms PCM overflow"));
            Line("Audio playback", (a.Underruns, "underruns"), (a.ConcealedMs, "ms concealed"),
                (a.CatchUpCuts, "catch-up cuts"), (a.CutMs, "ms skipped"));
            Line("Audio socket", (a.ReceiveErrors > 0 ? a.ReceiveErrors : null, "receive errors"),
                (a.SocketReopens > 0 ? a.SocketReopens : null, "socket reopens"),
                (a.LastSocketError > 0 ? a.LastSocketError : null, "last socket error"));
        }
        double? P50(Func<MetricsSample, double?> select) => session.Percentile(select, 50);
        Line("Audio latency, p50 of interval values",
            (P50(s => s.Audio?.Interval?.ReorderWaitP95Ms), "ms reorder wait p95"),
            (P50(s => s.Audio?.Interval?.PacketToQueueP95Ms), "ms packet to queue p95"),
            (P50(s => s.Audio?.Interval?.BufferedP50Ms), "ms buffered p50"),
            (P50(s => s.Audio?.Interval?.BufferedP95Ms), "ms buffered p95"),
            (P50(s => s.Audio?.Device?.EndpointMs), "ms endpoint"),
            (P50(s => s.Audio?.Device?.StreamLatencyMs), "ms stream latency"));
        var devices = session.Samples.Select(s => s.Audio?.Device).OfType<AudioDevice>().ToList();
        if (devices.Count > 0)
        {
            int active = devices.Count(d => d.LowLatency);
            output.WriteLine($"  Low-latency playback: {(devices[^1].LowLatency ? "active" : "inactive")} ({active}/{devices.Count} device samples active)");
            foreach (var reason in devices.Select(d => d.LowLatencyUnavailableReason).OfType<string>().Distinct())
                output.WriteLine($"  Low-latency unavailable: {reason}");
        }
    }

    private static void WriteTimeline(IEnumerable<MetricsSample> rows, TextWriter output)
    {
        output.WriteLine("utc | path | video Mbps | fps | dec95 | pres95 | rtt | missing | recoveries | underruns | buffered P50");
        static string Cell(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "-";
        foreach (var s in rows)
        {
            var v = s.Video?.Interval;
            output.WriteLine($"{s.Utc.UtcDateTime:HH:mm:ss.fff} | {s.Path.ToString().ToLowerInvariant()} | {Cell(v?.Mbps)} | {Cell(MetricsSummary.Fps(s))} | {Cell(v?.DecodeP95Ms)} | {Cell(v?.PresentP95Ms)} | {Cell(s.TcpRttMs)} | {Cell(s.Video?.Totals?.MissingPackets)} | {Cell(s.Video?.Totals?.CompletedRecoveries)} | {Cell(s.Audio?.Totals?.Underruns)} | {Cell(s.Audio?.Interval?.BufferedP50Ms)}");
        }
    }
}
