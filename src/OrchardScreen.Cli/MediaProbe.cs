using System.Diagnostics;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class MediaProbe
{
    /// <summary>A SetDisplayMessage to send At after the media starts: one display, or every display when DisplayId is null.</summary>
    internal sealed record Selection(TimeSpan At, uint? DisplayId);

    internal static async Task Run(RfbSession session, string? dump, TimeSpan duration, CancellationToken ct,
        IReadOnlyList<Selection>? selections = null, Func<CancellationToken, Task>? alongside = null)
    {
        FileStream? packets = null;
        MediaSession? tapped = null;
        // Without media, or once it ends, the session is back on framebuffer updates: time the first full frame.
        long ended = 0;
        var resumed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameUpdated += update =>
        {
            long since = Volatile.Read(ref ended);
            if (since != 0 && update.Framebuffer.IsComplete) resumed.TrySetResult(Stopwatch.GetElapsedTime(since));
        };
        async Task ReportResumed(string after)
        {
            try
            {
                var elapsed = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Console.WriteLine($"Framebuffer resumed: full frame {elapsed.TotalMilliseconds:0} ms after {after}");
            }
            catch (TimeoutException) { Console.WriteLine($"Framebuffer did not resume within 5 seconds after {after}"); }
        }
        var negotiated = new TaskCompletionSource<MediaSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.MediaStarted += media =>
        {
            if (dump is not null && media.State == MediaState.Negotiating)
            {
                packets = File.Create(dump + ".rtp");
                tapped = media;
                tapped.VideoPacketTap = packet => VideoDump.WritePacket(packets, packet);
            }
            void Changed(MediaState state)
            {
                if (state is MediaState.Unavailable or MediaState.Failed) Interlocked.CompareExchange(ref ended, Stopwatch.GetTimestamp(), 0);
                if (state != MediaState.Negotiating) negotiated.TrySetResult(media);
            }
            media.StateChanged += Changed;
            Changed(media.State);
        };

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task ReadLoop()
        {
            while (true) await session.ReadMessageAsync(reading.Token).ConfigureAwait(false);
        }
        var reader = ReadLoop();
        try
        {
            var ready = negotiated.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (await Task.WhenAny(ready, reader) == reader) await reader;
            MediaSession media;
            try { media = await ready; }
            catch (TimeoutException) { throw new IOException("Media negotiation did not complete within 10 seconds."); }
            var state = media.State;
            if (state == MediaState.Unavailable)
            {
                Console.WriteLine("The media announcement carries no ports; another viewer may hold the Mac's media session.");
                await ReportResumed("the announcement");
                return;
            }
            if (state == MediaState.Failed)
                throw new IOException("Media negotiation failed.");

            using var pictures = dump is null ? null : File.Create(dump + ".h265");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Stop the producer at the deadline, then drain every picture it accepted.
            using var closeMedia = stop.Token.Register(media.Dispose);
            stop.CancelAfter(duration);
            var started = Stopwatch.GetTimestamp();
            var selecting = Task.Run(async () =>
            {
                foreach (var selection in selections ?? [])
                {
                    var wait = selection.At - Stopwatch.GetElapsedTime(started);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, stop.Token);
                    await session.SelectDisplayAsync(selection.DisplayId is null, selection.DisplayId ?? 0, stop.Token);
                    Console.WriteLine($"{Stopwatch.GetElapsedTime(started).TotalSeconds:0.0}s SetDisplay {(selection.DisplayId?.ToString() ?? "all")}");
                }
                if (alongside is not null) await alongside(stop.Token);
            }, stop.Token);
            (int, (int, int)?)? lastPicture = null;
            long total = 0, reported = 0;
            var strips = new SortedDictionary<int, (long Pictures, long Bytes)>();
            try
            {
                try
                {
                    await foreach (var picture in media.Video.ReadAllAsync())
                    {
                        pictures?.Write(picture.Data);
                        media.ConfirmCapturedPicture(picture);
                        if ((picture.Generation, picture.CanvasSize) != lastPicture)
                            Console.WriteLine($"{Stopwatch.GetElapsedTime(started).TotalSeconds:0.0}s pictures: generation {picture.Generation}, canvas {picture.CanvasSize}");
                        lastPicture = (picture.Generation, picture.CanvasSize);
                        total++;
                        var second = (long)Stopwatch.GetElapsedTime(started).TotalSeconds;
                        if (second / 5 > reported / 5)
                        {
                            Console.WriteLine($"{second}s pictures so far: {total}");
                            reported = second;
                        }
                        var count = strips.GetValueOrDefault(picture.Strip);
                        strips[picture.Strip] = (count.Pictures + 1, count.Bytes + picture.Data.Length);
                    }
                }
                catch (IOException e) { Console.WriteLine($"Media failed: {e.Message}"); }
                try { await selecting; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { Console.WriteLine("Some SetDisplay or pointer steps did not finish before the probe ended"); }
                if (reader.IsCompleted) await reader;
                ct.ThrowIfCancellationRequested();
                await ReportResumed("media ended");
            }
            finally
            {
                media.Dispose();
                var snapshot = media.Snapshot;
                Console.WriteLine(snapshot.Stats);
                Console.WriteLine($"RTCP received={snapshot.Transport.RtcpReceived} sent={snapshot.Transport.RtcpSent}");
                foreach (var (strip, count) in strips)
                    Console.WriteLine($"  Strip {strip}: {count.Pictures} pictures, {count.Bytes} B");
            }
        }
        finally
        {
            await reading.CancelAsync();
            try { await reader; }
            catch (OperationCanceledException) when (reading.IsCancellationRequested && !ct.IsCancellationRequested) { }
            finally
            {
                if (tapped is not null) tapped.VideoPacketTap = null;
                packets?.Dispose();
            }
        }
    }
}
