using System.Diagnostics;
using RfbDesk.Protocol;

namespace RfbDesk.App.Remote;

/// <summary>A decoded strip picture. Arrived is when its last packet arrived; Decoded is when decoding ended.</summary>
internal readonly record struct StripPicture(int Strip, DecodedPicture Picture, long Arrived, long Decoded);

/// <summary>Decodes a media session's strip pictures on a worker and keeps only the newest picture of each
/// strip until the render thread takes them: a strip picture covers its whole strip, so older ones are
/// never needed. Until loss recovery exists, a decode error or a picture the session lost leaves later
/// pictures referencing missing data, so the feed stops media and the viewer falls back to RFB.</summary>
internal sealed class VideoFeed : IDisposable
{
    private readonly MediaSession media;
    private readonly Action changed;
    private readonly Func<HevcDecoder> createDecoder;
    private readonly Lock gate = new();
    private readonly Dictionary<int, StripPicture> latest = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private bool disposed;

    public VideoFeed(MediaSession media, Action changed, Func<HevcDecoder>? createDecoder = null)
    {
        this.media = media;
        this.changed = changed;
        this.createDecoder = createDecoder ?? (() => new HevcDecoder());
        media.PictureLost += Lost;
        worker = Task.Run(Run);
    }

    private void Lost() => media.Stop("The media session lost a picture.");

    internal static StripPicture? DecodePicture(HevcDecoder decoder, VideoAccessUnit unit,
        Action<VideoAccessUnit> acknowledge)
    {
        if (decoder.Decode(unit) is not { } picture) return null;
        var decoded = new StripPicture(unit.Strip, picture, unit.ArrivedTimestamp, Stopwatch.GetTimestamp());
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
        lock (gate)
        {
            var pictures = latest.Values.ToList();
            latest.Clear();
            return pictures;
        }
    }

    // Never faults: every failure stops media, which the viewer observes through MediaSession.StateChanged.
    private async Task Run()
    {
        HevcDecoder decoder;
        try { decoder = createDecoder(); }
        catch (Exception e)
        {
            media.Stop($"The HEVC decoder is unavailable: {e.Message}");
            return;
        }
        using (decoder)
        {
            Action<VideoAccessUnit> acknowledge = media.AcknowledgePicture;
            try
            {
                await foreach (var unit in media.Video.ReadAllAsync(stop.Token))
                {
                    if (DecodePicture(decoder, unit, acknowledge) is not { } decoded)
                    {
                        media.Stop("An HEVC picture failed to decode.");
                        return;
                    }
                    lock (gate)
                    {
                        if (disposed)
                        {
                            decoded.Picture.Dispose();
                            return;
                        }
                        if (latest.Remove(unit.Strip, out var older)) older.Picture.Dispose();
                        latest[unit.Strip] = decoded;
                    }
                    changed();
                }
            }
            // The channel ends with the reason media stopped, or with cancellation on Dispose.
            catch (Exception) when (stop.IsCancellationRequested || media.State == MediaState.Failed) { }
            catch (Exception e) { media.Stop($"Video decoding failed: {e.Message}"); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        media.PictureLost -= Lost;
        stop.Cancel();
        worker.Wait();
        foreach (var picture in Take()) picture.Picture.Dispose();
        stop.Dispose();
    }
}
