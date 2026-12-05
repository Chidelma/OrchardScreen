using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Windows.Video;

/// <summary>A decoded strip picture. Arrived is when its last packet arrived; Decoded is when decoding ended.</summary>
internal readonly record struct StripPicture(int Strip, uint RtpTimestamp, DecodedPicture Picture, long Arrived, long Decoded);

/// <summary>One decode worker owns the four strips' shared HEVC reference pictures.</summary>
internal sealed class VideoFeed : IDisposable
{
    private readonly (int Width, int Height) initialSize;
    private readonly MediaSession media;
    private readonly Action changed;
    private readonly MetricsRecorder? metrics;
    private readonly DecoderBackend backend;
    private string? softwareFallback;
    private readonly Lock gate = new();
    private DecodedStripBuffer? strips;
    private readonly CancellationTokenSource stop = new();
    private readonly Timer releaseTimer;
    private readonly Task worker;
    private bool disposed;

    internal MediaSession Media => media;

    public VideoFeed(MediaSession media, (int Width, int Height) initialSize, Action changed, MetricsRecorder? metrics = null,
        DecoderBackend backend = DecoderBackend.Auto)
    {
        this.initialSize = initialSize;
        this.media = media;
        this.changed = changed;
        this.metrics = metrics;
        this.backend = backend;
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
    public DecodedStripBatch? Take()
    {
        lock (gate)
        {
            int generation = media.VideoGeneration;
            if (strips is null || strips.Take(generation) is not { Count: > 0 } pictures) return null;
            return new(generation, strips.Height, pictures);
        }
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

    // The render thread can discover an incompatible device after the decoder has published frames.
    // Only the decode worker may replace its codec context. The FIR supplies fresh references.
    public void RequestSoftwareFallback(int generation, string reason)
    {
        Interlocked.CompareExchange(ref softwareFallback, reason, null);
        media.RequestVideoRecovery(generation);
    }

    private void RecordBackend(HevcDecoder decoder) => metrics?.SetVideoDecoder(
        decoder.Backend == DecoderBackend.Nvdec ? "nvdec" : "software", decoder.FallbackReason);

    private async Task Run()
    {
        HevcDecoder decoder;
        try { decoder = new(backend); }
        catch (Exception e)
        {
            media.Stop($"The HEVC decoder is unavailable: {e.Message}", MediaEndReason.DecoderUnavailable);
            return;
        }
        using (decoder)
        {
            RecordBackend(decoder);
            int decoderGeneration = 0;
            (int Width, int Height)? size = null;
            Action<VideoAccessUnit> acknowledge = media.AcknowledgePicture;
            try
            {
                await foreach (var unit in media.Video.ReadAllAsync(stop.Token))
                {
                    if (unit.Generation != media.VideoGeneration) continue;
                    if (Interlocked.Exchange(ref softwareFallback, null) is { } reason && decoder.Backend == DecoderBackend.Nvdec)
                    {
                        decoder.UseSoftware(reason);
                        RecordBackend(decoder);
                        // The renderer may have failed on an older batch after the worker decoded
                        // a newer generation's IDR. A fresh software context still needs an anchor.
                        if (!unit.Irap || unit.Strip != 0)
                        {
                            media.RequestVideoRecovery(unit.Generation);
                            continue;
                        }
                    }
                    if (unit.Generation != decoderGeneration)
                    {
                        if (!unit.Irap) continue;
                        decoder.ResetReferences();
                        decoderGeneration = unit.Generation;
                        size = null;
                    }
                    var previousBackend = decoder.Backend;
                    var picture = DecodePicture(decoder, unit, acknowledge);
                    if (previousBackend != decoder.Backend) RecordBackend(decoder);
                    if (picture is not { } decoded)
                    {
                        media.RequestVideoRecovery(unit.Generation);
                        continue;
                    }
                    var shape = (decoded.Picture.Width, decoded.Picture.Height);
                    if (size.HasValue && size != shape)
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
                        if (!size.HasValue)
                        {
                            // A queued picture carries the geometry of its offer. The session's current
                            // framebuffer can already belong to a later layout when decoding catches up.
                            var backing = unit.Layout is { } layout ? (layout.Width, layout.Height) : initialSize;
                            strips?.Dispose();
                            strips = new(backing.Width, backing.Height);
                            size = shape;
                        }
                        var previousDue = strips!.ReleaseAt;
                        update = strips.Add(unit.Generation, decoded);
                        if (strips.ReleaseAt is { } due && due != previousDue) ScheduleRelease(due);
                    }
                    metrics?.RecordStripDecoded(decoded.Arrived, decoded.Decoded);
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
