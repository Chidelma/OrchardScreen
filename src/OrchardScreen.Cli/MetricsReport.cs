using System.Globalization;
using System.Text.Json;
using OrchardScreen.Diagnostics;

namespace OrchardScreen.Cli;

internal static class MetricsReport
{
    internal const string Usage = "orchardscreen-cli metrics [metrics-directory | session-file.jsonl]";

    internal static void Write(string path, TextWriter output)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
            throw new FileNotFoundException($"No connection metrics found at {path}.");
        bool directory = Directory.Exists(path);
        string[] files = directory ? Directory.GetFiles(path, "session-*.jsonl") : [path];
        var sessions = new Dictionary<Guid, Summary>();
        int skipped = 0;
        foreach (string file in files)
        {
            FileStream stream;
            try { stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) when (directory) { continue; } // Rotated out after enumeration.
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                SessionMetricRow? row;
                try { row = JsonSerializer.Deserialize(line, SessionMetricJson.Default.SessionMetricRow); }
                catch (JsonException) { skipped++; continue; }
                if (row is not { Schema: 1 } || row.SessionId == Guid.Empty) { skipped++; continue; }
                if (!sessions.TryGetValue(row.SessionId, out var session))
                    sessions.Add(row.SessionId, session = new());
                session.Add(row);
            }
        }
        foreach (var session in sessions.Values.OrderBy(s => s.Last!.Utc)) session.Write(output);
        if (sessions.Count == 0) output.WriteLine("No session samples.");
        if (skipped != 0) output.WriteLine($"Skipped {skipped} incomplete, invalid or unsupported sample(s).");
    }

    private sealed class Summary
    {
        public SessionMetricRow? Last { get; private set; }
        private readonly List<double> rtt = [];
        private SessionMetricRow? slowestPresent, slowestUpdate;
        private double hevcMs, rfbMs, waitingMs, rfbPeak, videoPeak;
        private double? peakHevcFps;
        private long paintedUpdates;
        private readonly List<double> reorder = [], toQueue = [], buffered = [], bufferedP95 = [], endpoint = [], device = [];
        private int lowLatencyRows, deviceModeRows;

        public void Add(SessionMetricRow row)
        {
            if (Last is null || row.ElapsedMs >= Last.ElapsedMs) Last = row;
            switch (row.Path)
            {
                case "hevc": hevcMs += row.IntervalMs; break;
                case "rfb": rfbMs += row.IntervalMs; break;
                default: waitingMs += row.IntervalMs; break;
            }
            if (row.AudioReorderWaitP95Ms is double waitMs) reorder.Add(waitMs);
            if (row.AudioPacketToQueueP95Ms is double writeMs) toQueue.Add(writeMs);
            if (row.AudioBufferedMedianMs is double bufferedMs) buffered.Add(bufferedMs);
            if (row.AudioBufferedP95Ms is double bufferedP95Ms) bufferedP95.Add(bufferedP95Ms);
            if (row.AudioEndpointMs is double endpointMs) endpoint.Add(endpointMs);
            if (row.AudioDeviceLatencyMs is int deviceMs) device.Add(deviceMs);
            if (row.AudioLowLatency is bool lowLatency)
            {
                deviceModeRows++;
                if (lowLatency) lowLatencyRows++;
            }
            if (row.TcpRttMs is double ms) rtt.Add(ms);
            if (!row.Final && row.IntervalMs > 0 && row.HevcPresentedFrames is int frames)
                peakHevcFps = Math.Max(peakHevcFps ?? 0, frames * 1000.0 / row.IntervalMs);
            if (row.PacketToPresentP95Ms is double present && present > (slowestPresent?.PacketToPresentP95Ms ?? -1))
                slowestPresent = row;
            if (row.RfbRequestToFirstByteP95Ms is double update && update > (slowestUpdate?.RfbRequestToFirstByteP95Ms ?? -1))
                slowestUpdate = row;
            paintedUpdates += row.RfbPaintedUpdates;
            rfbPeak = Math.Max(rfbPeak, row.RfbUpdateMbps ?? 0);
            videoPeak = Math.Max(videoPeak, row.VideoMbps ?? 0);
        }

        public void Write(TextWriter output)
        {
            var last = Last!;
            void Line(FormattableString value) => output.WriteLine(value.ToString(CultureInfo.InvariantCulture));
            Line($"{last.Utc:u}  session {last.SessionId:N}  (last retained sample)");
            if (last.BuildId.HasValue) Line($"  Viewer build {last.BuildId:N}");
            if (last.BackingWidth.HasValue && last.BackingHeight.HasValue)
                Line($"  Remote framebuffer {last.BackingWidth}x{last.BackingHeight}");
            if (last.InputWidth.HasValue && last.InputHeight.HasValue)
                Line($"  Pointer coordinate space {last.InputWidth}x{last.InputHeight}");
            if (last.LastHevcCanvasWidth.HasValue && last.LastHevcCanvasHeight.HasValue)
                Line($"  Last presented HEVC canvas {last.LastHevcCanvasWidth}x{last.LastHevcCanvasHeight}");
            if (last.DecoderBackend is { } backend)
            {
                string fallback = last.DecoderFallbackReason is { } fallbackReason ? $" ({fallbackReason})" : "";
                Line($"  HEVC decoder: {backend}{fallback}");
            }
            Line($"  Last presented path across retained intervals: HEVC {hevcMs / 1000:F1}s, RFB {rfbMs / 1000:F1}s, no presentation yet {waitingMs / 1000:F1}s");
            if (rtt.Count > 0)
            {
                rtt.Sort();
                double Percentile(double fraction) => rtt[(int)Math.Ceiling(fraction * rtt.Count) - 1];
                Line($"  TCP RTT: median {Percentile(0.5):F2} ms, p95 {Percentile(0.95):F2} ms ({rtt.Count} samples)");
            }
            if (last.ExpectedPackets is > 0 && last.MissingPackets is long missing)
                Line($"  HEVC SRTP: peak {videoPeak:F2} Mbit/s, latest gaps {missing}/{last.ExpectedPackets} ({100.0 * missing / last.ExpectedPackets:F3}%), reordered {last.ReorderedPackets}");
            if (last.RecoveryAttempts is > 0 || last.VideoOverflows is > 0)
            {
                string overflows = last.VideoOverflows is > 0 ? $", {last.VideoOverflows} queue overflows" : "";
                Line($"  HEVC recovery: {last.CompletedRecoveries ?? 0}/{last.RecoveryAttempts ?? 0} completed, {last.RefreshRequestsSent ?? 0} keyframe requests sent{overflows}");
            }
            if (peakHevcFps is double fps)
                Line($"  Peak HEVC presentation rate {fps:F2} frames/s across complete intervals");
            if (slowestPresent is { } slow)
                Line($"  Highest HEVC interval p95, last packet to Present: {slow.PacketToPresentP95Ms:F2} ms at {slow.Utc:u}");
            WriteAudio(output, last);
            if (paintedUpdates > 0)
                Line($"  RFB: {paintedUpdates} painted updates, peak {rfbPeak:F2} Mbit/s");
            if (slowestUpdate is { } update)
                Line($"  Highest RFB interval p95, request to first byte: {update.RfbRequestToFirstByteP95Ms:F2} ms at {update.Utc:u}");
            if (last.MediaEndReason is { } reason) Line($"  Media ended: {reason}");
        }

        private static double? Median(List<double> samples)
        {
            if (samples.Count == 0) return null;
            samples.Sort();
            return (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
        }

        private void WriteAudio(TextWriter output, SessionMetricRow last)
        {
            static string? Format<T>(T? value, string format) where T : struct =>
                value.HasValue ? string.Format(CultureInfo.InvariantCulture, format, value.Value) : null;
            static string? Detail(string? value, string? detail) =>
                value is null ? detail : detail is null ? value : $"{value} ({detail})";
            void Line(string title, params string?[] parts)
            {
                string values = string.Join(", ", parts.OfType<string>());
                if (values.Length > 0) output.WriteLine($"  {title}: {values}");
            }

            Line("Audio losses", Format(last.AudioGapPackets, "{0} gap packets"), Format(last.AudioLatePackets, "{0} late"),
                Format(last.AudioQueueDrops, "{0} queue drops"), Format(last.AudioDecodeFailures, "{0} decode failures"),
                Format(last.AudioOverflowMs is > 0 ? last.AudioOverflowMs : null, "{0:F0} ms PCM overflow"));
            Line("Audio playback",
                Detail(Format(last.AudioUnderruns, "{0} underruns"), Format(last.AudioConcealedMs, "{0:F0} ms concealed")),
                Detail(Format(last.AudioCatchUpCuts, "{0} catch-up cuts"), Format(last.AudioCutMs, "{0:F0} ms skipped")));
            string? period = Format(Median(device), "stream latency {0:0.#} ms");
            if (lowLatencyRows > deviceModeRows / 2)
                period = period is null ? "low-latency" : $"{period}, low-latency";
            Line("Audio latency, median of interval values", Format(Median(reorder), "reorder wait p95 {0:F1} ms"),
                Format(Median(toQueue), "packet to queue p95 {0:F1} ms"), Format(Median(buffered), "buffered median {0:F1} ms"),
                Format(Median(bufferedP95), "buffered p95 {0:F1} ms"),
                Detail(Format(Median(endpoint), "endpoint {0:F1} ms"), period));
        }
    }
}
