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

    public unsafe void Upload(FrameRenderer gpu, DirtyBatch batch)
    {
        fixed (byte* data = batch.Pixels)
            foreach (var (r, offset) in batch.Patches)
            {
                if (r.Width == 0 || r.Height == 0) continue;
                var box = new Box(r.X, r.Y, 0, r.X + r.Width, r.Y + r.Height, 1);
                gpu.Context.UpdateSubresource(texture!, 0, box, (nint)(data + offset), (uint)r.Width * 4, 0);
            }
    }

    public void Dispose()
    {
        View?.Dispose();
        View = null;
        texture?.Dispose();
        texture = null;
    }
}
