using RfbDesk.Protocol;

internal static class MediaProbe
{
    internal static async Task Run(RfbSession session, string? dump, TimeSpan duration, CancellationToken ct)
    {
        FileStream? packets = null;
        var negotiated = new TaskCompletionSource<MediaSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.MediaStarted += media =>
        {
            if (dump is not null && media.State == MediaState.Negotiating)
            {
                packets = File.Create(dump + ".rtp");
                media.VideoPacketTap = packet => VideoDump.WritePacket(packets, packet);
            }
            void Changed(MediaState state)
            {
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
            if (media.State == MediaState.Unavailable)
                throw new IOException("The media announcement carries no ports; another viewer may hold the Mac's media session.");
            if (media.State == MediaState.Failed)
                throw new IOException("Media negotiation failed.");

            using var pictures = dump is null ? null : File.Create(dump + ".h265");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Stop the producer at the deadline, then drain every picture it accepted.
            using var closeMedia = stop.Token.Register(media.Dispose);
            stop.CancelAfter(duration);
            var strips = new SortedDictionary<int, (long Pictures, long Bytes)>();
            try
            {
                await foreach (var picture in media.Video.ReadAllAsync())
                {
                    pictures?.Write(picture.Data);
                    var count = strips.GetValueOrDefault(picture.Strip);
                    strips[picture.Strip] = (count.Pictures + 1, count.Bytes + picture.Data.Length);
                }
                if (!stop.IsCancellationRequested) await reader;
                ct.ThrowIfCancellationRequested();
            }
            finally
            {
                media.Dispose();
                Console.WriteLine(media.Stats);
                foreach (var (strip, count) in strips)
                    Console.WriteLine($"  Strip {strip}: {count.Pictures} pictures, {count.Bytes} B");
            }
        }
        finally
        {
            await reading.CancelAsync();
            try { await reader; }
            catch (OperationCanceledException) when (reading.IsCancellationRequested && !ct.IsCancellationRequested) { }
            finally { packets?.Dispose(); }
        }
    }
}
