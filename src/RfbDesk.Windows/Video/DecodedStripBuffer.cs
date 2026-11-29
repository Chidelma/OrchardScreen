namespace RfbDesk.Windows.Video;

/// <summary>Owns the latest decoded picture for each strip until the renderer takes it.
/// A new decoder generation replaces the previous canvas in a single batch.</summary>
internal sealed class DecodedStripBuffer(int frameWidth, int frameHeight) : IDisposable
{
    private readonly Dictionary<int, StripPicture> latest = [];
    private int generation;
    public bool Ready { get; private set; }

    internal static int CanvasHeight(int frameWidth, int frameHeight, int pictureWidth) =>
        (int)Math.Round((double)frameHeight * pictureWidth / frameWidth);

    /// <summary>Takes ownership. Returns true when this strip completes the first canvas of a generation.</summary>
    public bool Add(int pictureGeneration, StripPicture strip)
    {
        if (pictureGeneration != generation)
        {
            Clear();
            generation = pictureGeneration;
            Ready = false;
        }
        if (latest.Remove(strip.Strip, out var older)) older.Picture.Dispose();
        latest.Add(strip.Strip, strip);
        if (Ready) return false;
        int height = CanvasHeight(frameWidth, frameHeight, strip.Picture.Width);
        int required = (height + strip.Picture.Height - 1) / strip.Picture.Height;
        for (int i = 0; i < required; i++)
            if (!latest.ContainsKey(i)) return false;
        Ready = true;
        return true;
    }

    public List<StripPicture> Take(int currentGeneration)
    {
        if (!Ready || generation != currentGeneration) return [];
        var result = latest.Values.ToList();
        latest.Clear();
        return result;
    }

    private void Clear()
    {
        foreach (var strip in latest.Values) strip.Picture.Dispose();
        latest.Clear();
    }

    public void Dispose() => Clear();
}
