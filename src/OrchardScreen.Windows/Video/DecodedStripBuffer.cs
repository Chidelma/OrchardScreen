using System.Diagnostics;

namespace OrchardScreen.Windows.Video;

internal enum StripUpdate { Buffered, Published, FirstCanvas }

internal sealed record DecodedStripBatch(int Generation, int CanvasHeight, List<StripPicture> Pictures);

/// <summary>Groups a scrolling canvas by source timestamp. Partial updates remain immediate once
/// the source stops sending the whole desktop. The renderer takes only published pictures.</summary>
internal sealed class DecodedStripBuffer(int frameWidth, int frameHeight) : IDisposable
{
    private readonly Dictionary<int, StripPicture> pending = [], published = [];
    private readonly HashSet<int> seen = [];
    private int generation, required;
    public int Height { get; private set; }
    private uint? timestamp;
    private bool initialized, groupWholeFrame;

    // One 60 Hz source frame bounds the transition from full motion to a single dirty strip.
    private static readonly long FrameTicks = (Stopwatch.Frequency + 59) / 60;
    public long? ReleaseAt { get; private set; }

    internal static int CanvasHeight(int frameWidth, int frameHeight, int pictureWidth) =>
        (int)Math.Round((double)frameHeight * pictureWidth / frameWidth);

    public StripUpdate Add(int pictureGeneration, StripPicture strip)
    {
        if (pictureGeneration != generation)
        {
            Clear();
            generation = pictureGeneration;
        }
        if (required == 0)
        {
            Height = CanvasHeight(frameWidth, frameHeight, strip.Picture.Width);
            required = (Height + strip.Picture.Height - 1) / strip.Picture.Height;
        }

        var update = StripUpdate.Buffered;
        if (timestamp != strip.RtpTimestamp)
        {
            if (initialized && pending.Count != 0)
            {
                PublishPending();
                update = StripUpdate.Published;
            }
            groupWholeFrame = CoversCanvas(seen);
            timestamp = strip.RtpTimestamp;
            seen.Clear();
        }
        seen.Add(strip.Strip);

        if (initialized && !groupWholeFrame)
        {
            Replace(published, strip);
            return StripUpdate.Published;
        }

        Replace(pending, strip);
        if (CoversCanvas(pending.Keys))
        {
            PublishPending();
            if (initialized) return StripUpdate.Published;
            initialized = true;
            return StripUpdate.FirstCanvas;
        }
        // Initial and recovery canvases must receive all visible strips before publication.
        if (initialized) ReleaseAt ??= strip.Decoded + FrameTicks;
        return update;
    }

    public bool ReleaseIfDue(long now)
    {
        if (ReleaseAt is not { } due || now < due) return false;
        PublishPending();
        groupWholeFrame = false;
        return true;
    }

    private bool CoversCanvas(ICollection<int> indices)
    {
        if (indices.Count < required) return false;
        for (int i = 0; i < required; i++)
            if (!indices.Contains(i)) return false;
        return true;
    }

    private static void Replace(Dictionary<int, StripPicture> destination, StripPicture strip)
    {
        if (destination.Remove(strip.Strip, out var older)) older.Picture.Dispose();
        destination.Add(strip.Strip, strip);
    }

    private void PublishPending()
    {
        foreach (var strip in pending.Values) Replace(published, strip);
        pending.Clear();
        ReleaseAt = null;
    }

    public List<StripPicture> Take(int currentGeneration)
    {
        if (generation != currentGeneration || published.Count == 0) return [];
        var result = published.Values.ToList();
        published.Clear();
        return result;
    }

    private void Clear()
    {
        foreach (var strip in published.Values) strip.Picture.Dispose();
        foreach (var strip in pending.Values) strip.Picture.Dispose();
        published.Clear();
        pending.Clear();
        seen.Clear();
        initialized = false;
        required = Height = 0;
        timestamp = null;
        ReleaseAt = null;
    }

    public void Dispose() => Clear();
}
