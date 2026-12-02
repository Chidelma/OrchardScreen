using System.Diagnostics;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class ResizeProbe
{
    internal static async Task Run(RfbSession session, int renderWidth, int renderHeight, int logicalWidth,
        int logicalHeight, string? dump, TimeSpan duration, CancellationToken ct)
    {
        using var observing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (dump is not null) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dump))!);
        var clock = Stopwatch.StartNew();
        void Log(string message) => Console.WriteLine($"{clock.Elapsed.TotalSeconds:F3}s {message}");
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task video = Task.CompletedTask, audio = Task.CompletedTask;
        Action<MediaState>? mediaChanged = null;
        int phase = 0, layouts = 0, completedGeneration = -1, answered = 0, teardown = 0;
        var authenticatedAudio = new int[3];
        string[] phases = ["before request", "awaiting layout", "after layout"];
        var frames = new int[3];
        var cursors = new int[3];

        void Layout(DisplayLayout layout)
        {
            Interlocked.CompareExchange(ref phase, 2, 1);
            layouts++;
            Log($"0x451 {phases[phase]} logical={layout.LogicalWidth}x{layout.LogicalHeight} backing={layout.Width}x{layout.Height}");
        }
        void Frame(FrameUpdate update)
        {
            if (!update.Framebuffer.IsComplete) return;
            int p = Volatile.Read(ref phase);
            if (++frames[p] == 1)
                Log($"Complete RFB frame {phases[p]} {update.Framebuffer.Width}x{update.Framebuffer.Height}");
            if (!session.MediaRequested) first.TrySetResult();
        }
        void Cursor(CursorShape shape) => cursors[Volatile.Read(ref phase)]++;

        async Task Video(MediaSession media)
        {
            int generation = -1, strips = 0;
            long count = 0;
            FileStream? output = null;
            try
            {
                await foreach (var picture in media.Video.ReadAllAsync(observing.Token).ConfigureAwait(false))
                {
                    if (generation != picture.Generation)
                    {
                        if (generation >= 0) Log($"Video generation {generation} pictures={count} stripMask=0x{strips:x}");
                        output?.Dispose();
                        generation = picture.Generation;
                        count = strips = 0;
                        string path = $"{dump}.g{generation}.h265";
                        output = dump is null ? null : File.Create(path);
                        Log($"Video generation {generation} {phases[Volatile.Read(ref phase)]} " +
                            $"firstStrip={picture.Strip} IRAP={picture.Irap} DON={picture.Don}" +
                            (output is null ? "" : $" Annex B={path}"));
                    }
                    output?.Write(picture.Data);
                    media.ConfirmCapturedPicture(picture);
                    count++;
                    int bit = 1 << picture.Strip;
                    if ((strips & bit) != 0) continue;
                    strips |= bit;
                    if ((strips & 15) == 15)
                    {
                        Log($"Video generation {generation} received all four strips");
                        Volatile.Write(ref completedGeneration, generation);
                        first.TrySetResult();
                    }
                }
            }
            catch (IOException e)
            {
                if (Volatile.Read(ref teardown) == 0) failure.TrySetResult($"Video: {e.Message}");
                else if (media.EndReason != MediaEndReason.Disposed) throw;
            }
            finally
            {
                output?.Dispose();
                if (generation >= 0) Log($"Video generation {generation} pictures={count} stripMask=0x{strips:x}");
            }
        }

        async Task Audio(MediaSession media)
        {
            AudioPacket? previous = null, start = null;
            int previousPhase = -1, count = 0, gaps = 0;
            long previousTime = 0;
            BinaryWriter? output = null;
            void Report()
            {
                if (start is null || previous is null) return;
                Log($"Audio {phases[previousPhase]} SSRC={start.Ssrc:x8} packets={count} " +
                    $"sequence={start.Sequence}..{previous.Sequence} timestamp={start.RtpTimestamp}..{previous.RtpTimestamp} " +
                    $"discontinuities={gaps}");
            }
            try
            {
                await foreach (var packet in media.Audio.ReadAllAsync(observing.Token).ConfigureAwait(false))
                {
                    int p = Volatile.Read(ref phase);
                    long now = Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref authenticatedAudio[p]);
                    if (dump is not null && packet.Ssrc != previous?.Ssrc)
                    {
                        output?.Dispose();
                        string path = $"{dump}.audio-{packet.Ssrc:x8}.bin";
                        output = new BinaryWriter(File.Create(path));
                        Log($"AAC-ELD SSRC={packet.Ssrc:x8} packets={path}");
                    }
                    if (output is not null)
                    {
                        output.Write(checked((ushort)packet.Payload.Length));
                        output.Write(packet.Payload);
                    }
                    if (p != previousPhase || packet.Ssrc != previous?.Ssrc)
                    {
                        Report();
                        if (previous is not null)
                            Log($"Audio boundary {previous.Ssrc:x8}/{previous.Sequence}/{previous.RtpTimestamp} -> " +
                                $"{packet.Ssrc:x8}/{packet.Sequence}/{packet.RtpTimestamp} " +
                                $"deliveryGapMs={Stopwatch.GetElapsedTime(previousTime, now).TotalMilliseconds:F1}");
                        start = packet;
                        previousPhase = p;
                        count = gaps = 0;
                    }
                    if (previous is not null && previous.Ssrc == packet.Ssrc &&
                        (packet.Sequence != unchecked((ushort)(previous.Sequence + 1)) ||
                        packet.RtpTimestamp != unchecked(previous.RtpTimestamp + 480))) gaps++;
                    previous = packet;
                    previousTime = now;
                    count++;
                }
            }
            catch (IOException e)
            {
                if (Volatile.Read(ref teardown) == 0) failure.TrySetResult($"Audio: {e.Message}");
                else if (media.EndReason != MediaEndReason.Disposed) throw;
            }
            finally { output?.Dispose(); Report(); }
        }

        void MediaStarted(MediaSession media)
        {
            var sources = new HashSet<uint>();
            media.VideoPacketTap = packet =>
            {
                uint source = Wire.U32(packet, 8);
                if (sources.Add(source))
                    Log($"Video RTP {phases[Volatile.Read(ref phase)]} SSRC={source:x8} sequence={Wire.U16(packet, 2)}");
            };
            void Changed(MediaState state)
            {
                if (Volatile.Read(ref teardown) != 0) return;
                var reason = media.EndReason;
                Log($"Media {state} generation={media.VideoGeneration} end={reason}");
                if (state == MediaState.Active) Interlocked.Increment(ref answered);
                if (state is MediaState.Unavailable or MediaState.Failed)
                    failure.TrySetResult($"Media {state}: {reason}");
            }
            media.StateChanged += mediaChanged = Changed;
            Changed(media.State);
            video = Video(media);
            audio = Audio(media);
        }

        session.LayoutChanged += Layout;
        session.FrameUpdated += Frame;
        session.CursorChanged += Cursor;
        session.MediaStarted += MediaStarted;
        async Task Read()
        {
            while (true) await session.ReadMessageAsync(observing.Token).ConfigureAwait(false);
        }
        var reader = Read();
        async Task Observe(Task until)
        {
            Task completed = await Task.WhenAny(reader, failure.Task, until);
            if (failure.Task.IsCompletedSuccessfully) throw new IOException(await failure.Task);
            await completed;
        }
        try
        {
            try { await Observe(first.Task.WaitAsync(TimeSpan.FromSeconds(15), ct)); }
            catch (TimeoutException) { throw new IOException("No complete initial frame within 15 seconds."); }
            // Give the audio channel time to establish its ordinary sequence/timestamp cadence.
            if (session.MediaRequested) await Observe(Task.Delay(TimeSpan.FromSeconds(1), ct));
            Log($"Sending 0x1d render={renderWidth}x{renderHeight} logical={logicalWidth}x{logicalHeight}");
            int beforeGeneration = Volatile.Read(ref completedGeneration);
            int beforeAnswers = Volatile.Read(ref answered);
            Volatile.Write(ref phase, 1);
            await session.SetDisplaySizeAsync(renderWidth, renderHeight, logicalWidth, logicalHeight, ct);
            await Observe(Task.Delay(duration, ct));
            if (Volatile.Read(ref phase) != 2) throw new IOException("Resize timed out waiting for a 0x451 layout.");
            if (session.MediaRequested)
            {
                if (Volatile.Read(ref answered) <= beforeAnswers)
                    throw new IOException("No second media answer after the resize.");
                if (Volatile.Read(ref completedGeneration) <= beforeGeneration)
                    throw new IOException("No complete new four-strip generation after the resize.");
                if (Volatile.Read(ref authenticatedAudio[0]) == 0 || Volatile.Read(ref authenticatedAudio[2]) == 0)
                    throw new IOException("Missing authenticated audio before or after the resize.");
            }
            else if (Volatile.Read(ref frames[2]) == 0)
                throw new IOException("No complete framebuffer after the resize.");
            Log("Resize probe passed.");
        }
        finally
        {
            Volatile.Write(ref teardown, 1);
            if (session.Media?.Snapshot is { } ending) Log($"Media at end of observation: {ending.State} {ending.Stats}");
            await observing.CancelAsync();
            try { await reader; }
            catch (OperationCanceledException) when (observing.IsCancellationRequested) { }
            finally
            {
                session.LayoutChanged -= Layout;
                session.FrameUpdated -= Frame;
                session.CursorChanged -= Cursor;
                session.MediaStarted -= MediaStarted;
                if (session.Media is { } observed)
                {
                    observed.StateChanged -= mediaChanged;
                    observed.VideoPacketTap = null;
                }
                try { await Task.WhenAll(video, audio); }
                catch (OperationCanceledException) when (observing.IsCancellationRequested) { }
                Log($"0x451 layouts={layouts} media answers={session.Counts.GetValueOrDefault("media answer")}");
                for (int p = 0; p < phases.Length; p++)
                    Log($"RFB {phases[p]} paintedFullFrames={frames[p]} cursorEvents={cursors[p]}");
            }
        }
    }
}
