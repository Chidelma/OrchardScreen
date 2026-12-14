using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Rendering;

internal enum VideoCanvasUse { Discard, Accumulate, Present }

// The reader updates the selection alongside the pending framebuffer patches. The renderer
// takes a snapshot of both, so a fallback can only present pixels it has actually received.
internal readonly struct FrameSourceSelection(object? framebufferBeforeVideo)
{
    public FrameSourceSelection FramebufferUpdated(object framebuffer, bool complete) =>
        complete && !ReferenceEquals(framebuffer, framebufferBeforeVideo) ? default : this;

    internal static PresentationRegion CanvasRegion(PresentationRegion current, (int Width, int Height) shown,
        PresentationRegion? previous, bool receivingVideo = true) =>
        previous.HasValue && (!receivingVideo || current.PixelSize != shown) ? previous.Value : current;

    public VideoCanvasUse SelectVideoCanvas(bool receivingVideo, bool complete)
    {
        if (complete && (receivingVideo || framebufferBeforeVideo is not null)) return VideoCanvasUse.Present;
        return receivingVideo ? VideoCanvasUse.Accumulate : VideoCanvasUse.Discard;
    }
}
