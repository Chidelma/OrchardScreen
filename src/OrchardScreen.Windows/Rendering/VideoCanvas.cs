using OrchardScreen.Windows.Video;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OrchardScreen.Windows.Rendering;

/// <summary>The resident YUV planes for decoded strips. The viewer presents them once all rows have been uploaded.</summary>
internal sealed class VideoCanvas : IDisposable
{
    private readonly ID3D11Texture2D[] planes = new ID3D11Texture2D[3];
    private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[3];
    private int width, height, stripHeight, missing;
    private int generation;
    private bool[] covered = [];

    public int Width => width;
    public int Height => height;
    public bool Complete => width > 0 && missing == 0;
    public ID3D11ShaderResourceView Y => views[0];
    public ID3D11ShaderResourceView U => views[1];
    public ID3D11ShaderResourceView V => views[2];

    /// <summary>The first batch of a generation contains every visible strip. Keep the previous
    /// texture drawable until its replacement is fully uploaded on this D3D context.</summary>
    public static bool Upload(FrameRenderer gpu, DecodedStripBatch batch, ref VideoCanvas? current)
    {
        bool replace = current is null || current.generation != batch.Generation;
        var target = replace ? new VideoCanvas() : current!;
        try
        {
            if (replace)
            {
                var first = batch.Pictures[0].Picture;
                target.Resize(gpu, first.Width, batch.CanvasHeight, first.Height);
                target.generation = batch.Generation;
            }
            foreach (var strip in batch.Pictures)
                if (!target.Apply(gpu, strip.Strip, strip.Picture)) return false;
            if (!target.Complete) return false;
            if (replace)
            {
                current?.Dispose();
                current = target;
            }
            return true;
        }
        finally
        {
            if (!ReferenceEquals(target, current)) target.Dispose();
        }
    }

    public void Resize(FrameRenderer gpu, int width, int height, int stripHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stripHeight);
        var desc = new Texture2DDescription(Format.R8_UNorm, (uint)width, (uint)height,
            mipLevels: 1, bindFlags: BindFlags.ShaderResource);
        Dispose();
        try
        {
            for (int i = 0; i < planes.Length; i++)
            {
                planes[i] = gpu.Device.CreateTexture2D(desc);
                views[i] = gpu.Device.CreateShaderResourceView(planes[i]);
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
