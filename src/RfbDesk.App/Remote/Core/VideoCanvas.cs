using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RfbDesk.App.Remote;

internal sealed class VideoCanvas : IDisposable
{
    private readonly ID3D11Texture2D[] planes = new ID3D11Texture2D[3];
    private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[3];
    private int width, height;

    public ID3D11ShaderResourceView Y => views[0];
    public ID3D11ShaderResourceView U => views[1];
    public ID3D11ShaderResourceView V => views[2];

    public unsafe void Resize(FrameRenderer gpu, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var black = new byte[checked(width * height)];
        var desc = new Texture2DDescription(Format.R8_UNorm, (uint)width, (uint)height,
            mipLevels: 1, bindFlags: BindFlags.ShaderResource);
        Dispose();
        try
        {
            fixed (byte* data = black)
            {
                for (int i = 0; i < planes.Length; i++)
                {
                    if (i == 1) Array.Fill(black, (byte)128);
                    planes[i] = gpu.Device.CreateTexture2D(desc, new SubresourceData((nint)data, (uint)width));
                    views[i] = gpu.Device.CreateShaderResourceView(planes[i]);
                }
            }
            this.width = width;
            this.height = height;
        }
        catch { Dispose(); throw; }
    }

    public void Apply(FrameRenderer gpu, int strip, DecodedPicture picture)
    {
        long y0 = (long)strip * picture.Height;
        if (y0 < 0 || y0 >= height) return;
        int top = (int)y0;
        var box = new Box(0, top, 0, Math.Min(picture.Width, width),
            top + Math.Min(picture.Height, height - top), 1);
        for (int i = 0; i < planes.Length; i++)
            gpu.Context.UpdateSubresource(planes[i], 0, box, picture.Plane(i), checked((uint)picture.LineSize(i)), 0);
    }

    public void Dispose()
    {
        foreach (var view in views) view?.Dispose();
        foreach (var plane in planes) plane?.Dispose();
        Array.Clear(views);
        Array.Clear(planes);
        width = height = 0;
    }
}
