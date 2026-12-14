using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Media.Video;
using PixelFormat = Avalonia.Platform.PixelFormat;

namespace OrchardScreen.Linux;

internal sealed partial class RemoteView
{
    // Video. convertGate orders batches; the feed's threads never take it, so Take can't deadlock with them.
    private readonly Lock videoGate = new(), convertGate = new();
    private MediaSession? video;
    private VideoFeed? feed;
    private Action<MediaState>? videoState;
    private int videoPending;
    private byte[]? videoStaging;
    private int videoWidth, videoHeight, stripHeight;
    private bool[] covered = [];
    private (int Top, int Bottom)? videoDirty;
    private bool videoFlushPosted, videoComplete;
    private WriteableBitmap? videoPicture;
    // Which picture to show, by the rules Windows uses: after video stops, its last picture stays until a complete
    // framebuffer replaces it. Both guarded by videoGate.
    private FrameSourceSelection sources;
    private PresentationRegion? videoRegion;

    private void StartVideo(RfbSession owner, MediaSession media)
    {
        lock (videoGate)
        {
            if (session != owner || media == video) return;
            EndVideoLocked();
            if (media.State is MediaState.Unavailable or MediaState.Failed) return;
            video = media;
            var framebuffer = owner.Framebuffer;
            sources = new(framebuffer);
            // Software only: there is no GPU interop path to draw an NVDEC frame without downloading it.
            feed = new VideoFeed(media, (framebuffer.Width, framebuffer.Height), VideoChanged, backend: DecoderBackend.Software);
            videoState = state => { if (state == MediaState.Failed) EndVideo(media); };
            media.StateChanged += videoState;
            if (media.State == MediaState.Failed) EndVideoLocked();
        }
    }

    /// <summary>Ends <paramref name="media"/>'s video, or any video when null, and shows the framebuffer again.</summary>
    private void EndVideo(MediaSession? media)
    {
        lock (videoGate)
        {
            if (media is not null && media != video) return;
            EndVideoLocked();
        }
        Dispatcher.UIThread.Post(InvalidateVisual);
    }

    private void EndVideoLocked()
    {
        if (video is null) return;
        video.StateChanged -= videoState;
        var ended = feed;
        (video, feed, videoState, videoComplete) = (null, null, null, false);
        // The next feed starts a new canvas even at the same size: ApplyBatch rebuilds it when the staging is gone.
        (covered, videoStaging, videoDirty) = ([], null, null);
        // Disposing waits for the decode worker, which may be waiting to report a change; never under videoGate.
        if (ended is not null) Task.Run(ended.Dispose);
    }

    // Called by the decode worker and the feed's release timer, sometimes while the feed holds its own lock.
    private void VideoChanged()
    {
        if (Interlocked.Exchange(ref videoPending, 1) == 0) ThreadPool.QueueUserWorkItem(_ => ConvertVideo());
    }

    private void ConvertVideo()
    {
        lock (convertGate)
        {
            Volatile.Write(ref videoPending, 0);
            VideoFeed? current;
            lock (videoGate) current = feed;
            if (current?.Take() is not { } batch) return;
            bool post;
            try
            {
                lock (videoGate)
                {
                    if (feed != current) return;
                    ApplyBatch(batch);
                    post = videoDirty is not null && !videoFlushPosted;
                    if (post) videoFlushPosted = true;
                }
            }
            finally
            {
                foreach (var strip in batch.Pictures) strip.Picture.Dispose();
            }
            if (post) Dispatcher.UIThread.Post(FlushVideo, DispatcherPriority.Render);
        }
    }

    /// <summary>Converts each strip into its rows of the canvas: strip i starts at row i × strip height.</summary>
    private void ApplyBatch(DecodedStripBatch batch)
    {
        var first = batch.Pictures[0].Picture;
        if ((first.Width, batch.CanvasHeight, first.Height) != (videoWidth, videoHeight, stripHeight) || videoStaging is null)
        {
            (videoWidth, videoHeight, stripHeight) = (first.Width, batch.CanvasHeight, first.Height);
            videoStaging = new byte[videoWidth * videoHeight * 4];
            covered = new bool[(videoHeight + stripHeight - 1) / stripHeight];
            videoComplete = false;
        }
        foreach (var strip in batch.Pictures)
        {
            if ((uint)strip.Strip >= covered.Length || (strip.Picture.Width, strip.Picture.Height) != (videoWidth, stripHeight)) continue;
            int top = strip.Strip * stripHeight, rows = Math.Min(stripHeight, videoHeight - top);
            YuvToBgra.Convert(strip.Picture, videoStaging, videoWidth * 4, top, rows);
            covered[strip.Strip] = true;
            videoDirty = videoDirty is { } known ? (Math.Min(known.Top, top), Math.Max(known.Bottom, top + rows)) : (top, top + rows);
        }
        if (!videoComplete && covered.Length > 0 && Array.TrueForAll(covered, c => c)) videoComplete = true;
    }

    private void FlushVideo()
    {
        lock (videoGate)
        {
            videoFlushPosted = false;
            if (videoStaging is null || videoDirty is not { } rows) return;
            var size = new PixelSize(videoWidth, videoHeight);
            if (videoPicture is null || videoPicture.PixelSize != size)
            {
                Retire(videoPicture);
                videoPicture = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                rows = (0, videoHeight);
            }
            using (var buffer = videoPicture.Lock())
            {
                int rowBytes = videoWidth * 4;
                for (int y = rows.Top; y < rows.Bottom; y++)
                    Marshal.Copy(videoStaging, y * rowBytes, buffer.Address + y * buffer.RowBytes, rowBytes);
            }
            videoDirty = null;
        }
        InvalidateVisual();
    }
}
