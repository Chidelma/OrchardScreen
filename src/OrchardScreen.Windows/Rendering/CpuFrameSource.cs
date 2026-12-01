using OrchardScreen.Client;
using OrchardScreen.Viewer.Rendering;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OrchardScreen.Windows.Rendering;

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
