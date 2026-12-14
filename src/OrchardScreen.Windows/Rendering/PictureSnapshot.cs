using OrchardScreen.Desktop.Rendering;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OrchardScreen.Windows.Rendering;

/// <summary>A GPU copy of the picture as it was last presented, cropped to the picture itself, for a resize
/// transition to draw after the source it came from is gone.</summary>
internal sealed class PictureSnapshot : IDisposable
{
    private ID3D11Texture2D? texture;
    public ID3D11ShaderResourceView? View { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Copies <paramref name="rect"/> of the drawn frame, before it's presented. Returns the copied
    /// rectangle, which is <paramref name="rect"/> rounded out to whole pixels and clipped to the frame.</summary>
    public PictureRect? Capture(FrameRenderer gpu, ID3D11Texture2D frame, PictureRect rect)
    {
        var size = frame.Description;
        int left = Math.Max(0, (int)Math.Floor(rect.Left)), top = Math.Max(0, (int)Math.Floor(rect.Top));
        int right = Math.Min((int)size.Width, (int)Math.Ceiling(rect.Left + rect.Width));
        int bottom = Math.Min((int)size.Height, (int)Math.Ceiling(rect.Top + rect.Height));
        if (right <= left || bottom <= top) return null;
        if (texture is null || Width != right - left || Height != bottom - top)
        {
            Dispose();
            var desc = new Texture2DDescription(size.Format, (uint)(right - left), (uint)(bottom - top),
                mipLevels: 1, bindFlags: BindFlags.ShaderResource);
            texture = gpu.Device.CreateTexture2D(desc);
            View = gpu.Device.CreateShaderResourceView(texture);
            (Width, Height) = (right - left, bottom - top);
        }
        gpu.Context.CopySubresourceRegion(texture, 0, 0, 0, 0, frame, 0, new Box(left, top, 0, right, bottom, 1));
        return new(left, top, Width, Height);
    }

    public void Dispose()
    {
        View?.Dispose();
        View = null;
        texture?.Dispose();
        texture = null;
        Width = Height = 0;
    }
}
