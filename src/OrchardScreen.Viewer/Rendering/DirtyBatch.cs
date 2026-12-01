using System.Buffers;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Viewer.Rendering;

internal sealed class DirtyBatch : IDisposable
{
    public readonly record struct Patch(Rectangle Area, int Offset);
    public Patch[] Patches { get; }
    public byte[] Pixels { get; }
    public int ByteCount { get; }
    public BatchTiming Timing { get; set; }

    private DirtyBatch(Patch[] patches, int length)
    {
        Patches = patches;
        ByteCount = length;
        Pixels = ArrayPool<byte>.Shared.Rent(length);
    }

    public static DirtyBatch Copy(ReadOnlySpan<byte> bgra, int width, IReadOnlyList<Rectangle> regions)
    {
        var patches = new Patch[regions.Count];
        int length = 0;
        for (int i = 0; i < patches.Length; i++)
        {
            var r = regions[i];
            patches[i] = new(r, length);
            length = checked(length + r.Width * r.Height * 4);
        }
        var batch = new DirtyBatch(patches, length);
        try
        {
            foreach (var (r, offset) in patches)
                for (int y = 0; y < r.Height; y++)
                    bgra.Slice(((r.Y + y) * width + r.X) * 4, r.Width * 4)
                        .CopyTo(batch.Pixels.AsSpan(offset + y * r.Width * 4));
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(Pixels);
}
