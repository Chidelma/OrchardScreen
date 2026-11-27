using System.Buffers;
using RfbDesk.Protocol;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RfbDesk.App.Remote;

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

// The presenter only samples a shader-resource view. A decoder can supply a
// view on the same device without going through the CPU upload path.
internal sealed class CpuFrameSource(int width, int height) : IDisposable
{
    private readonly byte[] shadow = new byte[checked(width * height * 4)];
    private ID3D11Texture2D? texture;
    public ID3D11ShaderResourceView? View { get; private set; }

    public void Remember(DirtyBatch batch)
    {
        foreach (var (r, offset) in batch.Patches)
            for (int row = 0; row < r.Height; row++)
                batch.Pixels.AsSpan(offset + row * r.Width * 4, r.Width * 4)
                    .CopyTo(shadow.AsSpan(((r.Y + row) * width + r.X) * 4));
    }

    public unsafe void Bind(FrameRenderer gpu)
    {
        Dispose();
        fixed (byte* pixels = shadow)
        {
            var desc = new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)width, (uint)height,
                mipLevels: 1, bindFlags: BindFlags.ShaderResource);
            texture = gpu.Device.CreateTexture2D(desc, new SubresourceData((nint)pixels, (uint)width * 4));
        }
        View = gpu.Device.CreateShaderResourceView(texture);
    }

    public unsafe long Upload(FrameRenderer gpu, ReadOnlySpan<Rectangle> regions)
    {
        long bytes = 0;
        fixed (byte* data = shadow)
            foreach (var r in regions)
            {
                if (r.Width == 0 || r.Height == 0) continue;
                var box = new Box(r.X, r.Y, 0, r.X + r.Width, r.Y + r.Height, 1);
                byte* origin = data + ((long)r.Y * width + r.X) * 4;
                gpu.Context.UpdateSubresource(texture!, 0, box, (nint)origin, (uint)width * 4, 0);
                bytes += (long)r.Width * r.Height * 4;
            }
        return bytes;
    }

    public void Dispose()
    {
        View?.Dispose();
        View = null;
        texture?.Dispose();
        texture = null;
    }
}
