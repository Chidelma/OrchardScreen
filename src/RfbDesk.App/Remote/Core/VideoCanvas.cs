using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RfbDesk.App.Remote;

/// <summary>The full-screen YUV canvas that strip pictures are copied into. It shows the screen only once
/// every strip has arrived; until then the rows of missing strips are black.</summary>
internal sealed class VideoCanvas : IDisposable
{
    private readonly ID3D11Texture2D[] planes = new ID3D11Texture2D[3];
    private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[3];
    private int width, height, stripHeight, missing;
    private bool[] covered = [];

    public int Width => width;
    public int Height => height;
    public bool Complete => width > 0 && missing == 0;
    public ID3D11ShaderResourceView Y => views[0];
    public ID3D11ShaderResourceView U => views[1];
    public ID3D11ShaderResourceView V => views[2];

    /// <summary>Clears the canvas to black for strips of width × stripHeight that fill height rows.</summary>
    public unsafe void Resize(FrameRenderer gpu, int width, int height, int stripHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stripHeight);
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
            this.stripHeight = stripHeight;
            covered = new bool[(height + stripHeight - 1) / stripHeight];
            missing = covered.Length;
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Copies one strip, clipped to the canvas; a strip entirely below it is ignored. False when the
    /// picture's size differs from the canvas's strips, which leaves the canvas unchanged.</summary>
    public bool Apply(FrameRenderer gpu, int strip, DecodedPicture picture)
    {
        if ((picture.Width, picture.Height) != (width, stripHeight)) return false;
        if ((uint)strip >= covered.Length) return true;
        int top = strip * stripHeight;
        var box = new Box(0, top, 0, width, top + Math.Min(stripHeight, height - top), 1);
        for (int i = 0; i < planes.Length; i++)
            gpu.Context.UpdateSubresource(planes[i], 0, box, picture.Plane(i), checked((uint)picture.LineSize(i)), 0);
        if (!covered[strip])
        {
            covered[strip] = true;
            missing--;
        }
        return true;
    }

    public void Dispose()
    {
        foreach (var view in views) view?.Dispose();
        foreach (var plane in planes) plane?.Dispose();
        Array.Clear(views);
        Array.Clear(planes);
        width = height = stripHeight = missing = 0;
        covered = [];
    }
}
