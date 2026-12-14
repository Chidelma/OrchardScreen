using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Rendering;

internal static class DirtyRegion
{
    // Collapse redundant/adjacent patches (such as stacked strips or overlapping batches)
    // when merging into their bounding box saves UpdateSubresource calls without uploading much extra area.
    private const long MergeOverheadPixels = 16384;

    public static void Coalesce(List<Rectangle> regions)
    {
        int count = 0;
        for (int i = 0; i < regions.Count; i++)
            if (regions[i].Width > 0 && regions[i].Height > 0)
                regions[count++] = regions[i];
        if (count < regions.Count) regions.RemoveRange(count, regions.Count - count);
        if (regions.Count <= 1) return;

        int kept = 0;
        for (int i = 0; i < regions.Count; i++)
        {
            var r = regions[i];
            bool covered = false;
            for (int j = 0; j < regions.Count; j++)
            {
                if (i == j) continue;
                var o = regions[j];
                if (r == o) { if (j < i) { covered = true; break; } continue; }
                if (Contains(o, r)) { covered = true; break; }
            }
            if (!covered) regions[kept++] = r;
        }
        if (kept < regions.Count) regions.RemoveRange(kept, regions.Count - kept);
        if (regions.Count <= 1) return;

        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        long sumPixels = 0;
        foreach (var r in regions)
        {
            minX = Math.Min(minX, r.X);
            minY = Math.Min(minY, r.Y);
            maxX = Math.Max(maxX, r.X + r.Width);
            maxY = Math.Max(maxY, r.Y + r.Height);
            sumPixels += (long)r.Width * r.Height;
        }
        long unionPixels = (long)(maxX - minX) * (maxY - minY);
        if (unionPixels <= sumPixels + (long)(regions.Count - 1) * MergeOverheadPixels)
        {
            regions.Clear();
            regions.Add(new(minX, minY, maxX - minX, maxY - minY));
        }
    }

    private static bool Contains(Rectangle outer, Rectangle inner) =>
        inner.X >= outer.X && inner.Y >= outer.Y &&
        inner.X + inner.Width <= outer.X + outer.Width &&
        inner.Y + inner.Height <= outer.Y + outer.Height;
}
