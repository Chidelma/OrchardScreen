using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Windows.Video;

/// <summary>A decoded strip picture. Arrived is when its last packet arrived; Decoded is when decoding ended.</summary>
internal readonly record struct StripPicture(int Strip, uint RtpTimestamp, DecodedPicture Picture, long Arrived, long Decoded);

/// <summary>One decode worker owns the four strips' shared HEVC reference pictures.</summary>
internal sealed class VideoFeed : IDisposable
{
    private readonly Func<Framebuffer> getFramebuffer;
    private readonly MediaSession media;
    private readonly Action changed;
    private readonly SessionMetrics? metrics;
    private readonly Lock gate = new();
    private DecodedStripBuffer? strips;
    private readonly CancellationTokenSource stop = new();
    private readonly Timer releaseTimer;
    private readonly Task worker;
    private bool disposed;

    public VideoFeed(MediaSession media, Func<Framebuffer> getFramebuffer, Action changed, SessionMetrics? metrics = null)
    {
        this.getFramebuffer = getFramebuffer;
        this.media = media;
        this.changed = changed;
        this.metrics = metrics;
        media.RequireInitialVideoCanvas();
        releaseTimer = new Timer(ReleasePartial);
        worker = Task.Run(Run);
    }

    internal static StripPicture? DecodePicture(HevcDecoder decoder, VideoAccessUnit unit,
        Action<VideoAccessUnit> acknowledge)
    {
        if (decoder.Decode(unit) is not { } picture) return null;
        var decoded = new StripPicture(unit.Strip, unit.RtpTimestamp, picture, unit.ArrivedTimestamp, Stopwatch.GetTimestamp());
        try
        {
            acknowledge(unit);
            return decoded;
        }
        catch
        {
            picture.Dispose();
            throw;
        }
    }

    /// <summary>Newest decoded picture per strip since the last call. The caller disposes them.</summary>
    public List<StripPicture> Take()
    {
        lock (gate) return strips?.Take(media.VideoGeneration) ?? [];
    }

    private void ScheduleRelease(long due)
    {
        double ms = (due - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
        releaseTimer.Change(Math.Max(1, (int)Math.Ceiling(ms)), Timeout.Infinite);
    }

    private void ReleasePartial(object? state)
    {
        lock (gate)
        {
            if (disposed || strips?.ReleaseAt is not { } due) return;
            if (strips.ReleaseIfDue(Stopwatch.GetTimestamp())) changed();
            else ScheduleRelease(due); // A callback for an earlier group can arrive after rearming.
        }
    }

    private async Task Run()
    {
        HevcDecoder decoder;
        try { decoder = new(); }
        catch (Exception e)
        {
            media.Stop($"The HEVC decoder is unavailable: {e.Message}", MediaEndReason.DecoderUnavailable);
            return;
        }
        using (decoder)
        {
            int decoderGeneration = 0;
            (int Width, int Height)? size = null;
            Action<VideoAccessUnit> acknowledge = media.AcknowledgePicture;
            try
            {
                await foreach (var unit in media.Video.ReadAllAsync(stop.Token))
                {
                    if (unit.Generation != media.VideoGeneration) continue;
                    if (unit.Generation != decoderGeneration)
                    {
                        if (!unit.Irap) continue;
                        decoder.ResetReferences();
                        decoderGeneration = unit.Generation;
                    }
                    if (DecodePicture(decoder, unit, acknowledge) is not { } decoded)
                    {
                        media.RequestVideoRecovery(unit.Generation);
                        continue;
                    }
                    var shape = (decoded.Picture.Width, decoded.Picture.Height);
                    size ??= shape;
                    if (size != shape)
                    {
                        decoded.Picture.Dispose();
                        media.Stop("The video picture size changed.", MediaEndReason.PictureSizeChanged);
                        return;
                    }
                    StripUpdate update;
                    lock (gate)
                    {
                        if (disposed || media.VideoGeneration != unit.Generation)
                        {
                            decoded.Picture.Dispose();
                            continue;
                        }
                        if (strips is null)
                        {
                            // The Mac can report its backing dimensions between the offer and answer.
                            var framebuffer = getFramebuffer();
                            strips = new(framebuffer.Width, framebuffer.Height);
                        }
                        var previousDue = strips.ReleaseAt;
                        update = strips.Add(unit.Generation, decoded);
                        if (strips.ReleaseAt is { } due && due != previousDue) ScheduleRelease(due);
                    }
                    metrics?.Decoded(decoded.Arrived, decoded.Decoded);
                    if (update == StripUpdate.FirstCanvas) media.ConfirmVideoCanvas(unit.Generation);
                    if (update != StripUpdate.Buffered) changed();
                }
            }
            // The channel ends with the reason media stopped, or with cancellation on Dispose.
            catch (Exception) when (stop.IsCancellationRequested || media.State == MediaState.Failed) { }
            catch (Exception e) { media.Stop($"Video decoding failed: {e.Message}", MediaEndReason.DecodeFailed); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        stop.Cancel();
        worker.Wait();
        releaseTimer.Dispose();
        lock (gate) strips?.Dispose();
        stop.Dispose();
    }
}
