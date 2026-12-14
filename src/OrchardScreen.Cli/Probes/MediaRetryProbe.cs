using System.Diagnostics;
using System.Threading.Channels;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class MediaRetryProbe
{
    private sealed record Attempt(MediaSession Media, long Started, Task<long?> Answer);

    internal static async Task Run(RfbSession session, int cycles, TimeSpan phase, CancellationToken cancellation)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var ct = reading.Token;
        var starts = Channel.CreateUnbounded<Attempt>();
        long completeFrames = 0;
        void Frame(FrameUpdate update)
        {
            if (update.Framebuffer.IsComplete && session.Media?.State == MediaState.Failed)
                Interlocked.Increment(ref completeFrames);
        }
        // Subscribe before StartMedia sends the offer. A quick answer can arrive before RetryMediaAsync returns.
        void Media(MediaSession media)
        {
            long start = Stopwatch.GetTimestamp();
            var answer = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(MediaState state)
            {
                if (state == MediaState.Negotiating) return;
                media.StateChanged -= Changed;
                answer.TrySetResult(state == MediaState.Active ? Stopwatch.GetTimestamp() : null);
            }
            media.StateChanged += Changed;
            Changed(media.State);
            starts.Writer.TryWrite(new(media, start, answer.Task));
        }
        session.FrameUpdated += Frame;
        session.MediaStarted += Media;
        async Task Read()
        {
            try { while (true) await session.ReadMessageAsync(ct).ConfigureAwait(false); }
            finally { await reading.CancelAsync(); }
        }
        var reader = Read();
        try
        {
            for (int round = 0; ; round++)
            {
                if (round > 0 && !await session.RetryMediaAsync(ct)) throw new IOException($"Retry {round} could not start.");
                var attempt = await starts.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
                long? answer = await attempt.Answer.WaitAsync(TimeSpan.FromSeconds(11), ct);
                var media = attempt.Media;
                double? firstMs = null;
                long pictures = 0, audio = 0;
                if (answer.HasValue)
                {
                    using var sample = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sample.CancelAfter(phase);
                    // The audio channel carries only authenticated packets of this session's stream.
                    var sounds = Task.Run(async () =>
                    {
                        long count = 0;
                        try { await foreach (var _ in media.Audio.ReadAllAsync(sample.Token)) count++; }
                        catch (OperationCanceledException) { }
                        catch (IOException) { }
                        return count;
                    });
                    try
                    {
                        await foreach (var picture in media.Video.ReadAllAsync(sample.Token))
                        {
                            firstMs ??= Stopwatch.GetElapsedTime(attempt.Started, picture.ArrivedTimestamp).TotalMilliseconds;
                            media.ConfirmCapturedPicture(picture);
                            pictures++;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    catch (IOException) when (media.State == MediaState.Failed) { }
                    await sample.CancelAsync();
                    audio = await sounds;
                }
                static string Ms(double? ms) => ms.HasValue ? $"{ms:F1} ms" : "none";
                string label = round == 0 ? "Initial media" : $"Retry {round}";
                double? answerMs = answer is long received ? Stopwatch.GetElapsedTime(attempt.Started, received).TotalMilliseconds : null;
                Console.WriteLine($"{label}: answer {Ms(answerMs)}, first picture {Ms(firstMs)} from offer, " +
                    $"{pictures} pictures, {audio} audio packets, {media.State} {media.EndReason}");
                if (round == cycles) break;
                long before = Interlocked.Read(ref completeFrames);
                if (media.State == MediaState.Active)
                    media.Stop("Probe: simulated recovery timeout.", MediaEndReason.RecoveryTimeout);
                long stopped = Stopwatch.GetTimestamp();
                while (Interlocked.Read(ref completeFrames) == before && Stopwatch.GetElapsedTime(stopped).TotalSeconds < 5)
                    await Task.Delay(25, ct);
                Console.WriteLine($"Fallback {round + 1}: RFB resumed = {Interlocked.Read(ref completeFrames) > before}");
            }
        }
        finally
        {
            session.FrameUpdated -= Frame;
            session.MediaStarted -= Media;
            await reading.CancelAsync();
            try { await reader; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }
}
